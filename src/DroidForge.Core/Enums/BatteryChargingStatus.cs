namespace DroidForge.Core.Enums;

/// <summary>Battery charging status as defined by Android's BatteryManager constants.</summary>
public enum BatteryChargingStatus
{
    Unknown = 0,
    Charging,
    Discharging,
    NotCharging,
    Full,
}
