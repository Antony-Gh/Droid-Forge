namespace DroidForge.Application.Services;

/// <summary>
/// Coordinates exclusive ownership of a device's <c>localabstract:droidforge_mirror</c>
/// socket across Single Mirror (<see cref="ICleanMirrorService"/>) and Multi-Device Grid
/// (<see cref="IMultiDeviceMirrorService"/>) so both services cannot collide on the same device.
/// </summary>
public interface IMirrorSocketCoordinator
{
    bool TryAcquire(string serial, string owner, out string? activeOwner);

    void Release(string serial, string owner);
}

public sealed class MirrorSocketCoordinator : IMirrorSocketCoordinator
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    public bool TryAcquire(string serial, string owner, out string? activeOwner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        lock (_gate)
        {
            if (_owners.TryGetValue(serial, out var existing))
            {
                activeOwner = existing;
                return false;
            }

            _owners[serial] = owner;
            activeOwner = owner;
            return true;
        }
    }

    public void Release(string serial, string owner)
    {
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(owner))
        {
            return;
        }

        lock (_gate)
        {
            if (_owners.TryGetValue(serial, out var existing)
                && string.Equals(existing, owner, StringComparison.Ordinal))
            {
                _owners.Remove(serial);
            }
        }
    }
}
