using System.Security.Cryptography;
using System.Text;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Security;

public sealed record LinuxCredentialCapabilities(string Backend, bool UsesSecretService, bool UsesPrivateFileFallback);
internal interface ILinuxCredentialBackend
{
    PlatformResult<byte[]?> Read(string resource, string account);
    PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value);
    PlatformResult Delete(string resource, string account);
}

public sealed class LinuxCredentialStore : ICredentialStore, IKeyFileConsent
{
    private readonly ILinuxCredentialBackend _backend;
    private readonly KeyFileChoice? _choice;
    public LinuxCredentialStore() : this(CreateDefault(out var capabilities), capabilities,
        new KeyFileChoice(new LinuxPrivateFileService(), new LinuxAppPaths().StateDirectory)) { }
    internal LinuxCredentialStore(
        ILinuxCredentialBackend backend, LinuxCredentialCapabilities capabilities, KeyFileChoice? choice = null)
    { _backend = backend; Capabilities = capabilities; _choice = choice; }
    public LinuxCredentialCapabilities Capabilities { get; }
    public PlatformResult<byte[]?> Read(string resource, string account) { Validate(resource, account); return _backend.Read(resource, account); }
    public bool KeepsKeysInFile => Capabilities.UsesPrivateFileFallback;
    public bool IsConsentRequired => KeepsKeysInFile && _choice?.IsFileAllowed != true;
    public Func<Task<bool>>? AskUser { get; set; }
    public PlatformResult AllowKeyFile() => _choice?.AllowFile() ?? KeyFileConsent.Required();
    /// <summary>The one place every key write passes, so no caller writes a file the user has not chosen.</summary>
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
    {
        Validate(resource, account);
        return IsConsentRequired ? KeyFileConsent.Required() : _backend.Write(resource, account, value);
    }
    public PlatformResult Delete(string resource, string account) { Validate(resource, account); return _backend.Delete(resource, account); }
    private static ILinuxCredentialBackend CreateDefault(out LinuxCredentialCapabilities capabilities)
    {
        var tool = CommandClipboardBackend.FindExecutable("secret-tool");
        if (tool is not null && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        { capabilities = new("secret-service", true, false); return new SecretToolCredentialBackend(new DesktopCommandRunner(), tool); }
        var paths = new LinuxAppPaths();
        capabilities = new("private-file-0600", false, true);
        return new PrivateFileCredentialBackend(new LinuxPrivateFileService(), Path.Combine(paths.ConfigDirectory, "credentials"));
    }
    private static void Validate(string resource, string account)
    {
        if (string.IsNullOrWhiteSpace(resource) || string.IsNullOrWhiteSpace(account)
            || resource.Contains('\0') || account.Contains('\0')) throw new ArgumentException("Credential keys must be non-empty and contain no NUL.");
    }
}

/// <summary>
/// The user's choice to keep keys in a file. It lives with this device's state and not in the settings,
/// so no backup carries it. Only a "yes" is stored.
/// </summary>
internal sealed class KeyFileChoice(IPrivateFileService files, string stateDirectory)
{
    internal const string FileName = "key-storage-choice";
    private const string FileChosen = "file";
    private readonly string _path = Path.Combine(stateDirectory, FileName);
    private volatile bool _allowed;

    public bool IsFileAllowed => _allowed || (_allowed = files.ReadAllText(_path).Value?.Trim() == FileChosen);

    public PlatformResult AllowFile()
    {
        var saved = files.WriteAllTextAtomically(_path, FileChosen);
        if (saved.IsSuccess) _allowed = true;
        return saved;
    }
}

internal sealed class SecretToolCredentialBackend(IDesktopCommandRunner runner, string tool) : ILinuxCredentialBackend
{
    private const string Prefix = "hyperwhisper-bytes-v1:";
    public PlatformResult<byte[]?> Read(string resource, string account)
    {
        try
        {
            var result = runner.RunCapturingErrorAsync(tool, ["lookup", "resource", resource, "account", account], null,
                CancellationToken.None, TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            // secret-tool lookup exits 1 both when no item matches and on an error. A D-Bus failure prints
            // the reason on stderr, but a locked keyring whose unlock prompt is dismissed or cannot show
            // is as silent as a miss. So a silent exit 1 is only "nothing stored" when `search` (which
            // never prompts) lists no item either; anything else is a failed read, so a caller never
            // deletes a key that exists because the lookup failed (#2300).
            if (result.ExitCode != 0)
                return result is { ExitCode: 1, Output.Length: 0, Error.Length: 0 } && NoItemListed(resource, account)
                    ? PlatformResult<byte[]?>.Success(null)
                    : PlatformResult<byte[]?>.Failure("credential.read_failed", "Secret Service could not read the credential.");
            var encoded = Encoding.UTF8.GetString(result.Output).TrimEnd('\r', '\n');
            if (!encoded.StartsWith(Prefix, StringComparison.Ordinal)) return PlatformResult<byte[]?>.Failure("credential.invalid_encoding", "The stored credential has an invalid encoding.");
            return PlatformResult<byte[]?>.Success(Convert.FromBase64String(encoded[Prefix.Length..]));
        }
        catch (FormatException) { return PlatformResult<byte[]?>.Failure("credential.invalid_encoding", "The stored credential has an invalid encoding."); }
        catch { return PlatformResult<byte[]?>.Failure("credential.read_failed", "Secret Service could not read the credential."); }
    }
    private bool NoItemListed(string resource, string account)
    {
        var result = runner.RunAsync(tool, ["search", "resource", resource, "account", account], null,
            CancellationToken.None, TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        return result.ExitCode == 0 && result.Output.Length == 0;
    }
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
    {
        byte[]? input = null;
        try
        {
            input = Encoding.UTF8.GetBytes(Prefix + Convert.ToBase64String(value) + "\n");
            var result = runner.RunAsync(tool, ["store", "--label=HyperWhisper", "resource", resource, "account", account], input,
                CancellationToken.None, TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            return result.ExitCode == 0 ? PlatformResult.Success() : PlatformResult.Failure("credential.write_failed", "Secret Service could not write the credential.");
        }
        catch { return PlatformResult.Failure("credential.write_failed", "Secret Service could not write the credential."); }
        finally { if (input is not null) CryptographicOperations.ZeroMemory(input); }
    }
    public PlatformResult Delete(string resource, string account)
    {
        try { var result = runner.RunAsync(tool, ["clear", "resource", resource, "account", account], null,
            CancellationToken.None, TimeSpan.FromSeconds(8)).GetAwaiter().GetResult(); return result.ExitCode == 0 ? PlatformResult.Success() : PlatformResult.Failure("credential.delete_failed", "Secret Service could not delete the credential."); }
        catch { return PlatformResult.Failure("credential.delete_failed", "Secret Service could not delete the credential."); }
    }
}

internal sealed class PrivateFileCredentialBackend(IPrivateFileService files, string directory) : ILinuxCredentialBackend
{
    public PlatformResult<byte[]?> Read(string resource, string account) => files.ReadAllBytes(PathFor(resource, account));
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => files.WriteAllBytesAtomically(PathFor(resource, account), value);
    public PlatformResult Delete(string resource, string account) => files.Delete(PathFor(resource, account));
    private string PathFor(string resource, string account)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(resource + "\0" + account));
        return Path.Combine(directory, Convert.ToHexStringLower(key) + ".credential");
    }
}
