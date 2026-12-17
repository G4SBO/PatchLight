namespace PatchLight.Core;

// Pausing security updates is risky, so holds always end.
public static class HoldPolicy
{
    public const int DefaultDays = 14;
    public const int MaxDays = 35;

    // Windows sometimes leaves an update out of its list for a while. The update stays hidden, so its pause is
    // remembered this long after it ended, to resume the update if it comes back.
    public const int RememberDays = 90;
}
