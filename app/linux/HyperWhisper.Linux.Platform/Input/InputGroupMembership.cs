namespace HyperWhisper.Linux.Platform.Input;

/// <summary>The evdev open failures the window turns into a fix the user can follow.</summary>
public static class EvdevErrorCodes
{
    /// <summary>Every keyboard node refused with EACCES and /etc/group does not list the user.</summary>
    public const string PermissionDenied = "evdev_permission_denied";
    /// <summary>Every keyboard node refused, /etc/group lists the user, but this session predates it.</summary>
    public const string PermissionRelogin = "evdev_permission_relogin";
    /// <summary>Every keyboard node refused although the process already has the group: the udev rule is not applied.</summary>
    public const string PermissionRules = "evdev_permission_rules";
}

/// <summary>Where the running process stands with the hyperwhisper-input group.</summary>
internal enum InputGroupMembership
{
    /// <summary>/etc/group does not list the user in the group (or the group is missing).</summary>
    NotMember,
    /// <summary>/etc/group lists the user, but this login session started before they joined.</summary>
    NeedsRelogin,
    /// <summary>The running process already carries the group.</summary>
    Active,
}

/// <summary>The two facts the membership check reads, behind a seam so tests can fake them.</summary>
internal interface IInputGroupSource
{
    string UserName { get; }
    /// <summary>The text of /etc/group, or null when it cannot be read.</summary>
    string? ReadGroupFile();
    /// <summary>The process's group ids: getgroups(2) plus the effective group id.</summary>
    IReadOnlyCollection<uint> ProcessGroupIds();
}

internal static class InputGroupCheck
{
    /// <summary>The group the package's udev rule gives keyboard event nodes and /dev/uinput.</summary>
    public const string GroupName = "hyperwhisper-input";

    public static InputGroupMembership Check(IInputGroupSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        string? groupFile;
        try { groupFile = source.ReadGroupFile(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { groupFile = null; }
        if (groupFile is null) return InputGroupMembership.NotMember;

        foreach (var line in groupFile.Split('\n'))
        {
            // name:password:gid:member,member
            var fields = line.TrimEnd('\r').Split(':');
            if (fields.Length < 4 || !string.Equals(fields[0], GroupName, StringComparison.Ordinal)) continue;
            if (uint.TryParse(fields[2], out var gid) && source.ProcessGroupIds().Contains(gid))
                return InputGroupMembership.Active;
            var listed = fields[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains(source.UserName, StringComparer.Ordinal);
            return listed ? InputGroupMembership.NeedsRelogin : InputGroupMembership.NotMember;
        }
        return InputGroupMembership.NotMember;
    }
}

/// <summary>Reads /etc/group and the process's groups from /proc/self/status.</summary>
internal sealed class SystemInputGroupSource : IInputGroupSource
{
    public string UserName => Environment.UserName;

    public string? ReadGroupFile() => File.Exists("/etc/group") ? File.ReadAllText("/etc/group") : null;

    public IReadOnlyCollection<uint> ProcessGroupIds()
    {
        // "Groups:" is exactly what getgroups(2) returns; "Gid:" adds the effective group id.
        var ids = new HashSet<uint>();
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                var isGroups = line.StartsWith("Groups:", StringComparison.Ordinal);
                var isGid = line.StartsWith("Gid:", StringComparison.Ordinal);
                if (!isGroups && !isGid) continue;
                var values = line[(line.IndexOf(':') + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                foreach (var value in isGid ? values.Skip(1).Take(1) : values)
                    if (uint.TryParse(value, out var id)) ids.Add(id);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return ids;
    }
}
