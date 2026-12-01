namespace DroidForge.Core.Models;

/// <summary>A single Android system property (<c>getprop</c>) key/value pair.</summary>
public sealed record DeviceProperty(string Key, string Value);
