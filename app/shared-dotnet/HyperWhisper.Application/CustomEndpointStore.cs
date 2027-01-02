using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.Persistence;

/// <summary>
/// Add, edit, duplicate and delete for the custom OpenAI-compatible endpoints. The endpoints live in
/// the settings file and each API key in the credential store, so every operation writes to two
/// places. When either write fails, the other is put back, in memory and on disk, and the caller gets
/// a failure to show. Putting it back can fail too: that is <see cref="PartialCode"/>, never a plain
/// failure. macOS is the reference (CustomPostProcessingManager.swift).
/// </summary>
public sealed class CustomEndpointStore(PortableSettingsService settings, ICredentialStore credentials)
{
    public const string InvalidCode = "custom_endpoint.invalid";
    public const string NotFoundCode = "custom_endpoint.not_found";
    public const string SettingsFailedCode = "custom_endpoint.settings_failed";
    public const string CredentialFailedCode = "custom_endpoint.credential_failed";

    /// <summary>
    /// The operation failed and could not be undone completely. After a delete the endpoint is gone and
    /// its key may remain; after an add or a duplicate there is no endpoint and its key may remain; after
    /// an edit the endpoint is as it was, but its key may be the new one or missing.
    /// </summary>
    public const string PartialCode = "custom_endpoint.partial";

    private const string SettingsKey = "customEndpoints";
    private const string Resource = "HyperWhisper";

    private readonly PortableSettingsService _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    private readonly ICredentialStore _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));

    /// <summary>
    /// Raised after an endpoint was added, edited, duplicated or deleted, and after a
    /// <see cref="PartialCode"/> failure, since that leaves a change behind as well.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>The stored endpoints, or none when the stored value cannot be read.</summary>
    public IReadOnlyList<PortableCustomPostProcessingEndpoint> List() => TryLoad() ?? [];

    /// <summary>The stored key, or null when the endpoint has none.</summary>
    public PlatformResult<string?> ReadApiKey(Guid id)
    {
        var stored = ReadKey(id);
        if (stored.IsFailure) return PlatformResult<string?>.Failure(stored.Error!.Code, stored.Error.Message);
        if (stored.Value is not { Length: > 0 } bytes) return PlatformResult<string?>.Success(null);
        try { return PlatformResult<string?>.Success(Encoding.UTF8.GetString(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>
    /// Runs <see cref="Add"/>, <see cref="Update"/> or <see cref="Duplicate"/>. When its key write needs
    /// the user's choice of a file, nothing was stored: the user is asked, and a yes runs it once more.
    /// </summary>
    public async Task<PlatformResult<PortableCustomPostProcessingEndpoint>> SaveAsync(
        Func<CustomEndpointStore, PlatformResult<PortableCustomPostProcessingEndpoint>> save)
    {
        ArgumentNullException.ThrowIfNull(save);
        var result = save(this);
        if (result.Error?.Code != KeyFileConsent.RequiredCode) return result;
        var consent = await _credentials.EnsureKeyFileConsentAsync();
        return consent.IsSuccess ? save(this) : Failure(consent.Error!);
    }

    public PlatformResult<PortableCustomPostProcessingEndpoint> Add(string name, string url, string model, string? apiKey)
    {
        var endpoint = Build(Guid.NewGuid(), name, url, model);
        if (endpoint is null) return Invalid();
        if (TryLoad() is not { } endpoints) return Unreadable();
        return Append(endpoints, endpoint, KeyBytes(apiKey));
    }

    /// <summary>
    /// Saves an edited endpoint. A blank <paramref name="apiKey"/> keeps the stored key, as the macOS
    /// sheet does (CustomEndpointSheet.saveEndpoint passes nil for an empty field).
    /// </summary>
    public PlatformResult<PortableCustomPostProcessingEndpoint> Update(
        Guid id, string name, string url, string model, string? apiKey)
    {
        if (TryLoad() is not { } endpoints) return Unreadable();
        var index = endpoints.FindIndex(item => item.Id == id);
        if (index < 0) return NotFound();
        var endpoint = Build(id, name, url, model);
        if (endpoint is null) return Invalid();

        byte[]? previous = null;
        var key = KeyBytes(apiKey);
        var keyTouched = false;
        try
        {
            if (key is not null)
            {
                // Read first: without the old key a failed save could not put it back.
                var stored = ReadKey(id);
                if (stored.IsFailure) return Failure(stored.Error!);
                previous = stored.Value;
                if (previous is null || !previous.AsSpan().SequenceEqual(key))
                {
                    keyTouched = true;
                    if (WriteKey(id, key) is { IsFailure: true } refused)
                    {
                        // A backend may have dropped the old key before the new one failed.
                        return Failure(RestoreKey(id, previous) ? refused.Error! : Partial(KeyChanged));
                    }
                }
            }
            endpoints[index] = endpoint;
            if (Commit(endpoints) is { IsFailure: true } unsaved)
            {
                return Failure(!keyTouched || RestoreKey(id, previous) ? unsaved.Error! : Partial(KeyChanged));
            }
        }
        finally
        {
            Zero(key);
            Zero(previous);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return PlatformResult<PortableCustomPostProcessingEndpoint>.Success(endpoint);
    }

    /// <summary>
    /// Copies an endpoint and its key under a new id, at the end of the list, named by the shared
    /// "Name (copy)" rule. An unreadable key or a failed key write refuses the copy: it would look
    /// identical and fail at first use.
    /// </summary>
    public PlatformResult<PortableCustomPostProcessingEndpoint> Duplicate(Guid id)
    {
        if (TryLoad() is not { } endpoints) return Unreadable();
        var original = endpoints.Find(item => item.Id == id);
        if (original is null) return NotFound();
        var key = ReadKey(id);
        if (key.IsFailure) return Failure(key.Error!);
        var copy = original with { Id = Guid.NewGuid(), Name = LlmPostProcessing.NextCopyName(original.Name) };
        return Append(endpoints, copy, key.Value);
    }

    /// <summary>
    /// Removes an endpoint and its key. The settings go first, so the key is only destroyed once the
    /// endpoint is really gone; a key that cannot be removed puts the endpoint back. When that fails too
    /// the endpoint stays deleted, and <see cref="PartialCode"/> says so. A Mode that used
    /// the endpoint keeps its <c>custom:&lt;id&gt;</c> provider, as on macOS, and gets the raw transcript.
    /// </summary>
    public PlatformResult Delete(Guid id)
    {
        if (TryLoad() is not { } endpoints)
            return PlatformResult.Failure(SettingsFailedCode, "The stored custom endpoints could not be read.");
        var remaining = endpoints.Where(item => item.Id != id).ToList();
        if (remaining.Count == endpoints.Count)
            return PlatformResult.Failure(NotFoundCode, "The custom endpoint no longer exists.");
        if (Commit(remaining) is { IsFailure: true } unsaved) return unsaved;
        if (DeleteKey(id) is { IsFailure: true } kept)
        {
            if (Commit(endpoints).IsSuccess) return kept;
            var partial = Partial("The endpoint was deleted, but its API key may still be stored.");
            return PlatformResult.Failure(partial.Code, partial.Message);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return PlatformResult.Success();
    }

    /// <summary>Writes the key, then the list with <paramref name="endpoint"/> added. Zeroes the key.</summary>
    private PlatformResult<PortableCustomPostProcessingEndpoint> Append(
        List<PortableCustomPostProcessingEndpoint> endpoints, PortableCustomPostProcessingEndpoint endpoint, byte[]? key)
    {
        try
        {
            if (key is { Length: > 0 } && WriteKey(endpoint.Id, key) is { IsFailure: true } refused)
            {
                return Failure(DeleteKey(endpoint.Id).IsSuccess ? refused.Error! : Partial(KeyLeft));
            }
            endpoints.Add(endpoint);
            if (Commit(endpoints) is { IsFailure: true } unsaved)
            {
                return Failure(key is not { Length: > 0 } || DeleteKey(endpoint.Id).IsSuccess
                    ? unsaved.Error! : Partial(KeyLeft));
            }
        }
        finally { Zero(key); }
        Changed?.Invoke(this, EventArgs.Empty);
        return PlatformResult<PortableCustomPostProcessingEndpoint>.Success(endpoint);
    }

    /// <summary>Saves the list, or puts the previous one back in memory when the file cannot be written.</summary>
    private PlatformResult Commit(IReadOnlyList<PortableCustomPostProcessingEndpoint> endpoints)
    {
        var previous = _settings.Get<JsonElement?>(SettingsKey);
        _settings.Set(SettingsKey, endpoints);
        PlatformResult saved;
        try { saved = _settings.Save(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            saved = PlatformResult.Failure(SettingsFailedCode, exception.Message);
        }
        if (saved.IsSuccess) return saved;
        if (previous is { } value) _settings.Set(SettingsKey, value);
        else _settings.Remove(SettingsKey);
        return PlatformResult.Failure(SettingsFailedCode, saved.Error!.Message);
    }

    /// <summary>Null when the stored value is damaged, so an edit never overwrites it with a shorter list.</summary>
    private List<PortableCustomPostProcessingEndpoint>? TryLoad()
    {
        try { return (_settings.Get<PortableCustomPostProcessingEndpoint[]>(SettingsKey, []) ?? []).ToList(); }
        catch (JsonException) { return null; }
    }

    /// <summary>The trimmed endpoint, or null when the name is blank or the shared strict rule refuses it.</summary>
    private static PortableCustomPostProcessingEndpoint? Build(Guid id, string name, string url, string model)
    {
        var endpoint = new PortableCustomPostProcessingEndpoint(
            id, (name ?? string.Empty).Trim(), (url ?? string.Empty).Trim(), (model ?? string.Empty).Trim());
        return endpoint.Name.Length > 0
            && LlmPostProcessing.NormalizeCustomEndpoint(endpoint.EndpointUrl, endpoint.ModelName).Status
                == PortableEndpointStatus.Valid
            ? endpoint
            : null;
    }

    private static byte[]? KeyBytes(string? apiKey)
        => string.IsNullOrWhiteSpace(apiKey) ? null : Encoding.UTF8.GetBytes(apiKey.Trim());

    private static string AccountFor(Guid id) => $"CustomEndpoint_{id:D}";

    private PlatformResult<byte[]?> ReadKey(Guid id)
    {
        try
        {
            var stored = _credentials.Read(Resource, AccountFor(id));
            if (stored.IsSuccess) return stored;
        }
        catch (Exception) { /* Reported below; a store exception must not carry key text to the user. */ }
        return PlatformResult<byte[]?>.Failure(CredentialFailedCode, "The endpoint's API key could not be read.");
    }

    private PlatformResult WriteKey(Guid id, ReadOnlySpan<byte> key)
    {
        try
        {
            var written = _credentials.Write(Resource, AccountFor(id), key);
            if (written.IsSuccess || written.Error!.Code == KeyFileConsent.RequiredCode) return written;
        }
        catch (Exception) { /* As in ReadKey. */ }
        return PlatformResult.Failure(CredentialFailedCode, "The endpoint's API key could not be stored.");
    }

    private PlatformResult DeleteKey(Guid id)
    {
        try { if (_credentials.Delete(Resource, AccountFor(id)).IsSuccess) return PlatformResult.Success(); }
        catch (Exception) { /* As in ReadKey. */ }
        // An endpoint without a key has nothing to remove, whatever the store answers for that.
        var stored = ReadKey(id);
        if (stored is { IsSuccess: true, Value: null or { Length: 0 } }) return PlatformResult.Success();
        Zero(stored.Value);
        return PlatformResult.Failure(CredentialFailedCode, "The endpoint's API key could not be removed.");
    }

    /// <summary>Puts the old key, or its absence, back. False when that is not certain.</summary>
    private bool RestoreKey(Guid id, byte[]? previous)
    {
        if (previous is not { Length: > 0 }) return DeleteKey(id).IsSuccess;
        if (WriteKey(id, previous).IsSuccess) return true;
        // Most refused writes never touched the old key, so there is nothing to put back.
        var stored = ReadKey(id);
        try { return stored.IsSuccess && stored.Value.AsSpan().SequenceEqual(previous); }
        finally { Zero(stored.Value); }
    }

    private const string KeyChanged = "The changes were not saved, but the endpoint's API key may have changed.";
    private const string KeyLeft = "The endpoint was not stored, but its API key may still be.";

    /// <summary>The error for a failure that could not be undone. Announces the change it leaves behind.</summary>
    private PlatformError Partial(string message)
    {
        Changed?.Invoke(this, EventArgs.Empty);
        return new PlatformError(PartialCode, message);
    }

    private static void Zero(byte[]? bytes)
    {
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }

    private static PlatformResult<PortableCustomPostProcessingEndpoint> Failure(PlatformError error)
        => PlatformResult<PortableCustomPostProcessingEndpoint>.Failure(error.Code, error.Message);

    private static PlatformResult<PortableCustomPostProcessingEndpoint> Invalid()
        => PlatformResult<PortableCustomPostProcessingEndpoint>.Failure(
            InvalidCode, "Enter a name, an HTTP(S) endpoint URL without embedded credentials, and a model.");

    private static PlatformResult<PortableCustomPostProcessingEndpoint> NotFound()
        => PlatformResult<PortableCustomPostProcessingEndpoint>.Failure(
            NotFoundCode, "The custom endpoint no longer exists.");

    private static PlatformResult<PortableCustomPostProcessingEndpoint> Unreadable()
        => PlatformResult<PortableCustomPostProcessingEndpoint>.Failure(
            SettingsFailedCode, "The stored custom endpoints could not be read.");
}
