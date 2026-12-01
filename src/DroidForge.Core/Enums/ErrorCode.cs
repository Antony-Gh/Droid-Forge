namespace DroidForge.Core.Enums;

/// <summary>Categorized error codes used across the application.</summary>
public enum ErrorCode
{
    Unexpected = 0,
    ToolNotFound,
    ToolInvalid,
    ToolStartFailed,
    Timeout,
    Cancelled,
    DeviceNotFound,
    DeviceUnauthorized,
    DeviceOffline,
    PermissionDenied,
    CommandFailed,
    MalformedOutput,
    InvalidArgument,
    OperationConflict,
    ConfirmationDeclined,
    StorageError,
    ValidationFailed,
    PairingFailed,
    ConnectionRefused,
    VerificationFailed,
}
