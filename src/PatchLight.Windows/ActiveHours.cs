using System.Runtime.Versioning;
using Microsoft.Win32;
using PatchLight.Core;

namespace PatchLight.Windows;

// Where the active hours live on this PC, or a stand-in for the demo and the tests.
public sealed record ActiveHoursAccess(IPolicyValues Values, Func<bool> IsManaged, Func<int> Range, Func<bool> RestartPending,
    Func<TimeSpan> Uptime);

// "Fewer automatic restarts": Windows doesn't restart for updates on its own during active hours, at most 18 hours a
// day. Keeping the current hour in the middle of them means the PC is always inside while PatchLight runs.
public static class ActiveHours
{
    public const string Start = "ActiveHoursStart";
    public const string End = "ActiveHoursEnd";
    // What the person last picked in Windows Settings. Only read, never written, so a new choice can be told apart.
    public const string ChosenStart = "UserChoiceActiveHoursStart";
    public const string ChosenEnd = "UserChoiceActiveHoursEnd";
    // 1 = Windows adjusts the hours by itself. Missing means 1, so turning that off needs an explicit 0.
    public const string Automatic = "SmartActiveHoursState";

    private const int MinRange = 8;
    private const int MaxRange = 18;

    public static (int Start, int End) Window(int hour, int range)
    {
        var start = (hour - range / 2 + 24) % 24;
        return (start, (start + range) % 24);
    }

    // A company may allow fewer than 18 hours.
    public static int RangeFrom(int? setByPolicy, int? policyRange) =>
        setByPolicy == 1 && policyRange is { } range ? Math.Clamp(range, MinRange, MaxRange) : MaxRange;

    public static ActiveHoursBackup Read(IPolicyValues values) => new(
        values.Get(Start), values.Get(End), values.Get(ChosenStart), values.Get(ChosenEnd), values.Get(Automatic));

    // The backup, brought up to date with anything the person changed in Windows Settings since it was made.
    public static ActiveHoursBackup Refresh(IPolicyValues values, ActiveHoursBackup backup)
    {
        var now = Read(values);
        if (IsHour(now.ChosenStart) && IsHour(now.ChosenEnd)
            && (now.ChosenStart != backup.ChosenStart || now.ChosenEnd != backup.ChosenEnd))
            backup = backup with { Start = now.ChosenStart, End = now.ChosenEnd, ChosenStart = now.ChosenStart, ChosenEnd = now.ChosenEnd };
        // PatchLight writes 0, so a 1 is the person turning automatic hours back on.
        if (now.Automatic == 1) backup = backup with { Automatic = 1 };
        return backup;
    }

    public static void Shift(IPolicyValues values, int hour, int range)
    {
        var (start, end) = Window(hour, range);
        // First, or Windows could still replace the hours with its own.
        Write(values, Automatic, 0);
        Write(values, Start, start);
        Write(values, End, end);
    }

    // Puts back what was there. A value that didn't exist is removed again; a nonsense hour is left as it is now.
    public static void Restore(IPolicyValues values, ActiveHoursBackup backup)
    {
        if ((backup.Start is null || IsHour(backup.Start)) && (backup.End is null || IsHour(backup.End)))
        {
            Write(values, Start, backup.Start);
            Write(values, End, backup.End);
        }
        Write(values, Automatic, backup.Automatic);
    }

    private static bool IsHour(int? value) => value is >= 0 and <= 23;

    private static void Write(IPolicyValues values, string name, int? value)
    {
        if (values.Get(name) == value) return;
        if (value is { } number) values.Set(name, number);
        else values.Delete(name);
    }
}

// Windows lets normal users change these values, so no administrator permission is needed.
[SupportedOSPlatform("windows")]
public sealed class WindowsActiveHoursValues : IPolicyValues
{
    private const string KeyPath = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    private const string PolicyPath = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string DeviceManagementPath = @"SOFTWARE\Microsoft\PolicyManager\current\device\Update";
    private const string RestartPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired";

    public static ActiveHoursAccess CreateAccess() => new(new WindowsActiveHoursValues(), IsManaged, Range, RestartPending,
        () => TimeSpan.FromMilliseconds(Environment.TickCount64));

    public int? Get(string name) => GetDword(KeyPath, name);

    public void Set(string name, int value)
    {
        using var key = OpenForWriting();
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    public void Delete(string name)
    {
        using var key = OpenForWriting();
        // DeleteValue needs the same "set value" right normal users have.
        key.DeleteValue(name, throwOnMissingValue: false);
    }

    // Only the rights normal users have; asking for full write access would be refused.
    private static RegistryKey OpenForWriting() =>
        Registry.LocalMachine.OpenSubKey(KeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree,
            System.Security.AccessControl.RegistryRights.SetValue | System.Security.AccessControl.RegistryRights.QueryValues)
        ?? throw new IOException("The Windows Update settings key is missing.");

    private static bool IsManaged() =>
        GetDword(PolicyPath, "SetActiveHours") is not null
        || GetDword(DeviceManagementPath, ActiveHours.Start) is not null
        || GetDword(DeviceManagementPath, ActiveHours.End) is not null;

    private static int Range() =>
        ActiveHours.RangeFrom(GetDword(PolicyPath, "SetActiveHoursMaxRange"), GetDword(PolicyPath, "ActiveHoursMaxRange"));

    // Windows adds this key when an installed update waits for a restart.
    private static bool RestartPending()
    {
        using var key = Registry.LocalMachine.OpenSubKey(RestartPath);
        return key is not null;
    }

    private static int? GetDword(string path, string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(name) is int value ? value : null;
    }
}
