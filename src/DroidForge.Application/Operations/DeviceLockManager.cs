using DroidForge.Core.Enums;

namespace DroidForge.Application.Operations;

/// <summary>
/// Coordinates shared (read-only) and exclusive (state-changing) locks per device serial so incompatible
/// operations never run simultaneously on the same device.
/// </summary>
public sealed class DeviceLockManager
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, LockEntry> _entries = new(StringComparer.Ordinal);

    public bool TryAcquire(string? deviceSerial, DeviceLockMode mode, out IDisposable? releaser)
    {
        if (mode == DeviceLockMode.None || string.IsNullOrWhiteSpace(deviceSerial))
        {
            releaser = NoOpReleaser.Instance;
            return true;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(deviceSerial, out var entry))
            {
                entry = new LockEntry();
                _entries[deviceSerial] = entry;
            }

            if (mode == DeviceLockMode.Shared)
            {
                if (entry.ExclusiveHeld)
                {
                    releaser = null;
                    return false;
                }

                entry.SharedCount++;
                releaser = new Releaser(this, deviceSerial, DeviceLockMode.Shared);
                return true;
            }

            if (entry.ExclusiveHeld || entry.SharedCount > 0)
            {
                releaser = null;
                return false;
            }

            entry.ExclusiveHeld = true;
            releaser = new Releaser(this, deviceSerial, DeviceLockMode.Exclusive);
            return true;
        }
    }

    private void Release(string deviceSerial, DeviceLockMode mode)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(deviceSerial, out var entry))
            {
                return;
            }

            if (mode == DeviceLockMode.Shared && entry.SharedCount > 0)
            {
                entry.SharedCount--;
            }
            else if (mode == DeviceLockMode.Exclusive)
            {
                entry.ExclusiveHeld = false;
            }

            if (!entry.ExclusiveHeld && entry.SharedCount == 0)
            {
                _entries.Remove(deviceSerial);
            }
        }
    }

    private sealed class LockEntry
    {
        public int SharedCount { get; set; }
        public bool ExclusiveHeld { get; set; }
    }

    private sealed class NoOpReleaser : IDisposable
    {
        public static NoOpReleaser Instance { get; } = new();
        public void Dispose() { }
    }

    private sealed class Releaser(DeviceLockManager owner, string serial, DeviceLockMode mode) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(serial, mode);
            }
        }
    }
}
