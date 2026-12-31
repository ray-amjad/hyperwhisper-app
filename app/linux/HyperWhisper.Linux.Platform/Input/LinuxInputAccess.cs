namespace HyperWhisper.Linux.Platform.Input;

/// <summary>
/// Which step gives this user the keyboard and paste devices, for a screen that offers the step
/// instead of reporting a failed shortcut start. The answer is one of the three codes such a start
/// reports, so both screens show the same words.
/// </summary>
public static class LinuxInputAccess
{
    public static string MissingStep() => MissingStep(new SystemInputGroupSource());

    internal static string MissingStep(IInputGroupSource source) => InputGroupCheck.Check(source) switch
    {
        InputGroupMembership.NeedsRelogin => EvdevErrorCodes.PermissionRelogin,
        InputGroupMembership.Active => EvdevErrorCodes.PermissionRules,
        _ => EvdevErrorCodes.PermissionDenied,
    };
}
