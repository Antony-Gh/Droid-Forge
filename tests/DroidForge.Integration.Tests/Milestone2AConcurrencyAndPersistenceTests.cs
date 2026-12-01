using DroidForge.Application.Operations;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Integration.Tests;

public sealed class Milestone2AConcurrencyAndPersistenceTests : IDisposable
{
    private readonly string _tempDir;

    public Milestone2AConcurrencyAndPersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-m2a-integ-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup locks.
        }
    }

    [Fact]
    public async Task MultiDeviceConcurrentOperations_MaintainLockIsolationAndSqliteConsistency()
    {
        var dbPath = Path.Combine(_tempDir, "droidforge.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var migrator = new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance);
        await migrator.MigrateAsync();

        var opRepo = new SqliteOperationRepository(factory);
        using var engine = new OperationEngine(
            opRepo,
            new AutoConfirm(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance);
        await engine.InitializeAsync();

        var devAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDevA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var devBCompletedWhileDevAHeld = false;

        // 1. Start an Exclusive operation on Device A and hold it open.
        var devATask = engine.RunAsync(new OperationDefinition
        {
            Name = "Device A Exclusive Maintenance",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = "DEVICE_A_001",
            LockMode = DeviceLockMode.Exclusive,
            ExecuteAsync = async ctx =>
            {
                devAStarted.TrySetResult();
                ctx.LogInfo("Holding Device A exclusive lock.");
                await releaseDevA.Task.WaitAsync(ctx.CancellationToken);
                return Result.Success();
            },
        });

        await devAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. Simultaneously run an Exclusive operation on Device B and two Shared operations on Device C,
        //    plus a conflicting Exclusive operation on Device A.
        var devBTask = engine.RunAsync(new OperationDefinition
        {
            Name = "Device B Exclusive Work",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = "DEVICE_B_002",
            LockMode = DeviceLockMode.Exclusive,
            ExecuteAsync = async ctx =>
            {
                await Task.Delay(25, ctx.CancellationToken);
                devBCompletedWhileDevAHeld = true;
                return Result.Success();
            },
        });

        var devCShared1 = engine.RunAsync(new OperationDefinition
        {
            Name = "Device C Shared Read 1",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = "DEVICE_C_003",
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx => { await Task.Delay(25, ctx.CancellationToken); return Result.Success(); },
        });

        var devCShared2 = engine.RunAsync(new OperationDefinition
        {
            Name = "Device C Shared Read 2",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = "DEVICE_C_003",
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx => { await Task.Delay(25, ctx.CancellationToken); return Result.Success(); },
        });

        var devAConflictTask = engine.RunAsync(new OperationDefinition
        {
            Name = "Device A Conflicting Exclusive",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = "DEVICE_A_001",
            LockMode = DeviceLockMode.Exclusive,
            ExecuteAsync = _ => Task.FromResult(Result.Success()),
        });

        // Wait for B, C1, C2, and conflict while A is STILL holding its lock!
        var (_, resB) = await devBTask;
        var (_, resC1) = await devCShared1;
        var (_, resC2) = await devCShared2;
        var (recConflict, resConflict) = await devAConflictTask;

        Assert.True(resB.IsSuccess);
        Assert.True(devBCompletedWhileDevAHeld);
        Assert.True(resC1.IsSuccess);
        Assert.True(resC2.IsSuccess);
        Assert.False(resConflict.IsSuccess);
        Assert.Equal(ErrorCode.OperationConflict, resConflict.Error.Code);
        Assert.Equal(OperationState.Failed, recConflict.State);

        // Release Device A and verify completion.
        releaseDevA.TrySetResult();
        var (recA, resA) = await devATask;
        Assert.True(resA.IsSuccess);
        Assert.Equal(OperationState.Completed, recA.State);

        // Verify zero persistence failures and 100% SQLite consistency across all 5 persisted records.
        Assert.Equal(0, engine.PersistenceFailureCount);
        var persisted = await opRepo.GetRecentAsync(20);
        Assert.Equal(5, persisted.Count);
        Assert.Equal(4, persisted.Count(r => r.State == OperationState.Completed));
        Assert.Equal(1, persisted.Count(r => r.State == OperationState.Failed && r.Error?.Code == ErrorCode.OperationConflict));
        Assert.All(persisted, r => Assert.NotEmpty(r.Log));
    }

    private sealed class AutoConfirm : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
