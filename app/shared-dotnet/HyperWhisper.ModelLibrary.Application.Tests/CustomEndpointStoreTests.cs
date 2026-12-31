using System.Text;
using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// Add, edit, duplicate and delete over both stores, and what is left behind when one of them fails.
/// Every "unchanged" check reads the settings in memory AND from a second service over the same file.
/// </summary>
static class CustomEndpointStoreTests
{
    private const string Url = "http://localhost:11434/v1/chat/completions";

    public static void Run()
    {
        AddWritesBothStores();
        AddFailuresLeaveNothing();
        EditKeepsReplacesAndRefuses();
        TestResultFollowsWhatWasTested();
        EditFailuresRestoreBothStores();
        DuplicateCopiesTheKey();
        DuplicateFailuresLeaveNothing();
        DeleteRemovesTheKey();
        DeleteFailuresKeepTheEndpoint();
        FailedUndoIsReportedAsPartial();
        DamagedSettingsAreNotOverwritten();
        ModeEditorFollowsEditsAndDeletes();
    }

    public static void RunRows(PortableModelManager manager)
    {
        using var library = new ModelLibraryViewModel(manager);
        var catalogRows = library.Items.Count;
        Check(library.Items.All(item => !item.IsCustomEndpoint), "a catalog row offers the endpoint actions");
        var valid = new PortableCustomPostProcessingEndpoint(Guid.NewGuid(), "Mine (English)", Url, "llama3.2");
        var imported = new PortableCustomPostProcessingEndpoint(
            Guid.NewGuid(), "Imported", "https://user:hunter2@example.com/v1/chat/completions?api_key=hunter3", "m");
        library.SetCustomEndpoints([valid, imported]);
        var rows = library.Items.Where(item => item.IsCustomEndpoint).ToList();
        Check(library.Items.Count == catalogRows + 2 && rows.Count == 2, "the endpoints did not become rows");
        Check(library.CustomEndpointsSummary.StartsWith("2 custom endpoints", StringComparison.Ordinal),
            "the endpoint summary was not recounted: " + library.CustomEndpointsSummary);
        Check(rows[0].DisplayName == "Mine (English)" && rows[0].SubtitleText == "llama3.2 • localhost:11434/v1/chat/completions",
            $"the row reads '{rows[0].DisplayName}' / '{rows[0].SubtitleText}'");
        Check(!rows[1].SubtitleText.Contains("hunter", StringComparison.Ordinal)
            && !rows[1].DetailToolTip.Contains("hunter", StringComparison.Ordinal), "a secret in the URL is on screen");
        Check(rows.All(row => !row.NeedsCredential && !row.CanDelete && !row.CanDownload),
            "an endpoint row still offers a model action");

        // The row cuts a long address, the tooltip does not.
        var longUrl = valid with { EndpointUrl = "https://a-long-host-name.example.com/openai/v1/chat/completions" };
        library.SetCustomEndpoints([longUrl]);
        var longRow = library.Items.Single(item => item.IsCustomEndpoint);
        Check(longRow.SubtitleText == "llama3.2 • a-long-host-name.example.com/openai/v..."
            && longRow.DetailToolTip == "llama3.2 • a-long-host-name.example.com/openai/v1/chat/completions",
            $"a long address reads '{longRow.SubtitleText}' / '{longRow.DetailToolTip}'");

        // Windows' rule: this machine and the private network are offline and installed.
        library.SetCustomEndpoints([]);
        var offlineRows = library.Items.Count(item => item.IsLocal);
        var cloudRows = catalogRows - offlineRows;
        foreach (var (host, local) in new[]
        {
            ("localhost:1234", true), ("127.0.0.1", true), ("[::1]:80", true), ("studio.local", true), ("10.1.2.3", true),
            ("172.16.0.1", true), ("172.31.0.1", true), ("192.168.1.5", true), ("169.254.1.1", true), ("[fe80::1]", true),
            ("172.15.0.1", false), ("172.32.0.1", false), ("192.169.1.5", false), ("8.8.8.8", false),
            ("localhost.example.com", false), ("[2001:db8::1]", false),
        })
        {
            library.SetCustomEndpoints([valid with { EndpointUrl = $"http://{host}/v1/chat/completions" }]);
            Check(library.LibrarySummary.EndsWith(local
                    ? $": {cloudRows} Cloud, {offlineRows + 1} Offline, 1 Installed"
                    : $": {cloudRows + 1} Cloud, {offlineRows} Offline, 0 Installed", StringComparison.Ordinal),
                $"{host} was counted wrongly: {library.LibrarySummary}");
            library.DeploymentFilter = ModelDeployment.Local;
            Check(library.Items.Any(item => item.IsCustomEndpoint) == local, $"the Offline filter is wrong for {host}");
            library.DeploymentFilter = ModelDeployment.Cloud;
            Check(library.Items.Any(item => item.IsCustomEndpoint) != local, $"the Cloud filter is wrong for {host}");
            library.DeploymentFilter = null;
            var row = library.Items.Single(item => item.IsCustomEndpoint);
            Check(!row.CanDelete && !row.CanDownload && !row.HasRuntimeBadge && row.GaugeBrushKey == "HwAccentBrush",
                $"the row for {host} offers a model action or is greyed");
        }

        foreach (var verdict in new bool?[] { null, true, false })
        {
            library.SetCustomEndpoints([valid with { LastTestSuccess = verdict }]);
            var row = library.Items.Single(item => item.IsCustomEndpoint);
            Check(row.IsEndpointVerified == (verdict == true) && row.IsEndpointFailed == (verdict == false), $"the row does not show the verdict {verdict}");
        }

        library.SetCustomEndpoints([valid with { Name = "Renamed" }]);
        Check(library.Items.Single(item => item.IsCustomEndpoint).DisplayName == "Renamed", "an edited endpoint kept its old row");
        library.SetCustomEndpoints([]);
        Check(library.Items.Count == catalogRows
            && library.CustomEndpointsSummary.StartsWith("No custom endpoints", StringComparison.Ordinal),
            "a deleted endpoint kept its row");
    }

    private static void AddWritesBothStores()
    {
        var fixture = new Fixture();
        var added = fixture.Store.Add("  Mine ", $" {Url} ", " llama3.2 ", " secret ");
        Check(added.IsSuccess && added.Value is { Name: "Mine", EndpointUrl: Url, ModelName: "llama3.2" }, "add did not trim or store");
        Check(fixture.Saved().SequenceEqual([added.Value!]) && fixture.Key(added.Value!.Id) == "secret", "add did not reach both stores");
        Check(fixture.ChangedCount == 1, "add did not announce the change");
        var keyless = fixture.Store.Add("Local", Url, "llama3.2", " ");
        Check(keyless.IsSuccess && fixture.Key(keyless.Value!.Id) is null, "a blank key was stored");
        foreach (var (name, url, model) in new[] { (" ", Url, "m"), ("n", "localhost:11434", "m"), ("n", Url, " ") })
            Check(fixture.Store.Add(name, url, model, "x").Error?.Code == CustomEndpointStore.InvalidCode, "an invalid endpoint was stored");
        fixture.CheckUnchanged([added.Value!, keyless.Value!], keys: 1, "a refused add");
    }

    private static void AddFailuresLeaveNothing()
    {
        foreach (var throws in new[] { false, true })
        {
            var fixture = new Fixture();
            fixture.Keys.FailWrite = true;
            fixture.Keys.Throws = throws;
            Check(fixture.Store.Add("Mine", Url, "m", "secret").Error?.Code == CustomEndpointStore.CredentialFailedCode,
                "a failed key write was not reported");
            fixture.CheckUnchanged([], keys: 0, "add with a failed key write");
        }
        var unwritable = new Fixture();
        unwritable.Files.FailWrites = true;
        Check(unwritable.Store.Add("Mine", Url, "m", "secret").Error?.Code == CustomEndpointStore.SettingsFailedCode,
            "a failed settings write was not reported");
        unwritable.CheckUnchanged([], keys: 0, "add with a failed settings write");
    }

    private static void EditKeepsReplacesAndRefuses()
    {
        var fixture = new Fixture();
        var first = fixture.Store.Add("First", Url, "a", "one").Value!;
        var second = fixture.Store.Add("Second", Url, "b", "two").Value!;
        var writes = fixture.Keys.Writes;
        // macOS: an empty key field saves with a nil key, which keeps the stored one.
        Check(fixture.Store.Update(first.Id, "First!", Url, "a2", "").IsSuccess && fixture.Key(first.Id) == "one",
            "a cleared key field lost the stored key");
        Check(fixture.Store.Update(first.Id, "First!", Url, "a2", "one").IsSuccess && fixture.Keys.Writes == writes,
            "an unchanged key was written again");
        Check(fixture.Saved().SequenceEqual([first with { Name = "First!", ModelName = "a2" }, second]),
            "an edit moved the endpoint or changed another one");
        Check(fixture.Store.Update(first.Id, "First!", Url, "a2", "new").IsSuccess
            && fixture.Key(first.Id) == "new" && fixture.Key(second.Id) == "two", "a new key was not stored");
        var before = fixture.Saved();
        Check(fixture.Store.Update(first.Id, "x", "ftp://host", "m", "other").Error?.Code == CustomEndpointStore.InvalidCode
            && fixture.Key(first.Id) == "new", "an invalid edit was saved");
        Check(fixture.Store.Update(Guid.NewGuid(), "x", Url, "m", "other").Error?.Code == CustomEndpointStore.NotFoundCode,
            "an edit of a missing endpoint was not refused");
        fixture.CheckUnchanged(before, keys: 2, "a refused edit");
    }

    private static void TestResultFollowsWhatWasTested()
    {
        var fixture = new Fixture();
        var plain = fixture.Store.Add("Plain", Url, "a", "one").Value!;
        Check(plain is { LastTestSuccess: null, LastTestedAt: null }, "an untested endpoint has a verdict");
        var tested = fixture.Store.Add("Tested", Url, "a", "one", tested: true).Value!;
        Check(tested is { LastTestSuccess: true, LastTestedAt: not null } && fixture.Saved()[1] == tested, "the verdict was not stored");
        Check(fixture.Store.Update(tested.Id, "Renamed", Url, "a", "one").Value is { LastTestSuccess: true } renamed
            && renamed.LastTestedAt == tested.LastTestedAt, "a rename dropped the verdict");
        Check(fixture.Store.Duplicate(tested.Id).Value is { LastTestSuccess: true }, "the copy lost the verdict");
        Check(fixture.Store.Update(tested.Id, "Renamed", Url, "b", "").Value is { LastTestSuccess: null, LastTestedAt: null }, "another model kept the verdict");
        Check(fixture.Store.Update(tested.Id, "Renamed", Url, "b", "", tested: false).Value is { LastTestSuccess: false }, "a failed test was not stored");
        Check(fixture.Store.Update(tested.Id, "Renamed", Url, "b", "two").Value is { LastTestSuccess: null }, "another key kept the verdict");
        fixture.Store.Update(tested.Id, "Renamed", Url, "b", "two", tested: true);
        Check(fixture.Store.Update(tested.Id, "Renamed", Url + "?v=2", "b", "").Value is { LastTestSuccess: null }, "another address kept the verdict");
        var json = System.Text.Json.JsonSerializer.Serialize(plain);
        Check(!json.Contains("lastTest", StringComparison.Ordinal), "an untested endpoint writes empty fields: " + json);
    }

    private static void EditFailuresRestoreBothStores()
    {
        var faults = new (string Name, Action<Fixture> Break, string Code)[]
        {
            ("key read", f => f.Keys.FailRead = true, CustomEndpointStore.CredentialFailedCode),
            ("key write", f => f.Keys.FailWrite = true, CustomEndpointStore.CredentialFailedCode),
            ("key write that drops the old key", f => f.Keys.DropOnNextWrite = true, CustomEndpointStore.CredentialFailedCode),
            ("settings write", f => f.Files.FailWrites = true, CustomEndpointStore.SettingsFailedCode),
        };
        foreach (var (name, damage, code) in faults)
        {
            var fixture = new Fixture();
            var endpoint = fixture.Store.Add("Mine", Url, "m", "old").Value!;
            damage(fixture);
            Check(fixture.Store.Update(endpoint.Id, "Other", Url, "m", "new").Error?.Code == code, $"{name}: not reported");
            fixture.Repair();
            Check(fixture.Key(endpoint.Id) == "old", $"{name}: the old key was lost");
            fixture.CheckUnchanged([endpoint], keys: 1, $"edit with a failed {name}");
        }
        // A key added by the failed edit is taken out again.
        var keyless = new Fixture();
        var local = keyless.Store.Add("Mine", Url, "m", null).Value!;
        keyless.Files.FailWrites = true;
        Check(keyless.Store.Update(local.Id, "Mine", Url, "m", "new").IsFailure, "a failed settings write was not reported");
        keyless.CheckUnchanged([local], keys: 0, "edit that added a key");
    }

    private static void DuplicateCopiesTheKey()
    {
        var fixture = new Fixture();
        var original = fixture.Store.Add("Mine", Url, "m", "secret").Value!;
        var last = fixture.Store.Add("Last", Url, "m", null).Value!;
        var copy = fixture.Store.Duplicate(original.Id).Value!;
        Check(copy == original with { Id = copy.Id, Name = "Mine (copy)" } && copy.Id != original.Id, "the copy differs");
        Check(fixture.Saved().SequenceEqual([original, last, copy]), "the copy is not at the end of the list");
        Check(fixture.Key(copy.Id) == "secret" && fixture.Key(original.Id) == "secret", "the key was not copied");
        Check(fixture.Store.Duplicate(copy.Id).Value!.Name == "Mine (copy 2)", "the copy number did not go up");
        Check(fixture.Store.Duplicate(last.Id) is { IsSuccess: true } plain && fixture.Key(plain.Value!.Id) is null,
            "an endpoint without a key did not duplicate");
        Check(fixture.Store.Duplicate(Guid.NewGuid()).Error?.Code == CustomEndpointStore.NotFoundCode,
            "a missing endpoint was duplicated");
    }

    private static void DuplicateFailuresLeaveNothing()
    {
        foreach (var damage in new Action<Fixture>[]
            { f => f.Keys.FailRead = true, f => f.Keys.FailWrite = true, f => f.Files.FailWrites = true })
        {
            var fixture = new Fixture();
            var original = fixture.Store.Add("Mine", Url, "m", "secret").Value!;
            damage(fixture);
            Check(fixture.Store.Duplicate(original.Id).IsFailure, "a failed duplicate was not reported");
            fixture.Repair();
            fixture.CheckUnchanged([original], keys: 1, "a failed duplicate");
        }
    }

    private static void DeleteRemovesTheKey()
    {
        var fixture = new Fixture();
        var first = fixture.Store.Add("First", Url, "m", "one").Value!;
        var second = fixture.Store.Add("Second", Url, "m", "two").Value!;
        Check(fixture.Store.Delete(first.Id).IsSuccess && fixture.Key(first.Id) is null, "delete left the key behind");
        fixture.CheckUnchanged([second], keys: 1, "the other endpoint after a delete", changed: 3);
        Check(fixture.Store.Delete(first.Id).Error?.Code == CustomEndpointStore.NotFoundCode, "a second delete was not refused");
        // A store may answer a failure for a key that never existed; that must not block the delete.
        var local = fixture.Store.Add("Local", Url, "m", null).Value!;
        fixture.Keys.FailDelete = true;
        Check(fixture.Store.Delete(local.Id).IsSuccess && fixture.Saved().SequenceEqual([second]),
            "an endpoint without a key could not be deleted");
    }

    private static void DeleteFailuresKeepTheEndpoint()
    {
        foreach (var damage in new Action<Fixture>[] { f => f.Keys.FailDelete = true, f => f.Files.FailWrites = true })
        {
            var fixture = new Fixture();
            var endpoint = fixture.Store.Add("Mine", Url, "m", "secret").Value!;
            damage(fixture);
            Check(fixture.Store.Delete(endpoint.Id).IsFailure, "a failed delete was not reported");
            fixture.Repair();
            Check(fixture.Key(endpoint.Id) == "secret", "a failed delete lost the key");
            fixture.CheckUnchanged([endpoint], keys: 1, "a failed delete");
        }
    }

    /// <summary>
    /// The second store fails and so does putting the first one back. The answer must be the partial
    /// code, the change must be announced, and memory and disk must agree on the endpoints that are left.
    /// </summary>
    private static void FailedUndoIsReportedAsPartial()
    {
        const string old = "sk-old", replacement = "sk-new";
        PlatformError? Edit(Fixture f, Guid id) => f.Store.Update(id, "Other", Url, "m", replacement).Error;
        void SettingsThenKeyWrite(Fixture f)
        {
            f.Files.FailWrites = true;
            f.Files.OnFail = () => f.Keys.FailWrite = true;
        }
        void SettingsAndKeyDelete(Fixture f) => f.Files.FailWrites = f.Keys.FailDelete = true;
        void KeyWriteStoresThenFails(Fixture f) => f.Keys.StoreThenFailNextWrite = f.Keys.FailDelete = true;

        // Endpoint is whether the original endpoint is left; Key is its key afterwards; Keys counts all keys.
        var cases = new (string Name, string? Before, Action<Fixture> Break, Func<Fixture, Guid, PlatformError?> Act,
            bool Endpoint, string? Key, int Keys)[]
        {
            ("delete, endpoint not put back", old, f =>
            {
                f.Keys.FailDelete = true;
                f.Keys.OnFail = () => f.Files.FailWrites = true;
            }, (f, id) => f.Store.Delete(id).Error, false, old, 1),
            ("edit, settings failed, old key refused", old, SettingsThenKeyWrite, Edit, true, replacement, 1),
            ("edit, settings failed, added key not removed", null, SettingsAndKeyDelete, Edit, true, replacement, 1),
            ("edit, key write dropped the old key, old key refused", old, f =>
            {
                f.Keys.DropOnNextWrite = true;
                f.Keys.OnFail = () => f.Keys.FailWrite = true;
            }, Edit, true, null, 0),
            ("add, settings failed, key not removed", old, SettingsAndKeyDelete,
                (f, _) => f.Store.Add("New", Url, "m", replacement).Error, true, old, 2),
            ("add, key write failed late, key not removed", old, KeyWriteStoresThenFails,
                (f, _) => f.Store.Add("New", Url, "m", replacement).Error, true, old, 2),
            ("duplicate, settings failed, key not removed", old, SettingsAndKeyDelete,
                (f, id) => f.Store.Duplicate(id).Error, true, old, 2),
        };
        foreach (var (name, before, damage, act, endpointLeft, key, keys) in cases)
        {
            var fixture = new Fixture();
            var endpoint = fixture.Store.Add("Mine", Url, "m", before).Value!;
            damage(fixture);
            var error = act(fixture, endpoint.Id);
            Check(error?.Code == CustomEndpointStore.PartialCode, $"{name}: reported as {error?.Code ?? "success"}");
            Check(!error!.Message.Contains("sk-", StringComparison.Ordinal), $"{name}: the message carries a key");
            fixture.Repair();
            Check(fixture.Key(endpoint.Id) == key, $"{name}: the test did not leave the key it describes");
            fixture.CheckUnchanged(endpointLeft ? [endpoint] : [], keys, name, changed: 2);
        }
    }

    private static void DamagedSettingsAreNotOverwritten()
    {
        var fixture = new Fixture();
        fixture.Settings.Set("customEndpoints", "not a list");
        Check(fixture.Store.List().Count == 0
            && fixture.Store.Add("Mine", Url, "m", "secret").Error?.Code == CustomEndpointStore.SettingsFailedCode
            && fixture.Settings.Get<string>("customEndpoints") == "not a list" && fixture.Keys.Count == 0,
            "damaged endpoint settings were overwritten");
    }

    /// <summary>The mode editor holds its mode's endpoint; saving the mode must not undo a library action.</summary>
    private static void ModeEditorFollowsEditsAndDeletes()
    {
        var fixture = new Fixture();
        var endpoint = fixture.Store.Add("Mine", Url, "m", "secret").Value!;
        // The repository is never reached: selecting a mode and re-reading its endpoint stay in memory.
        var modes = new ModesViewModel(null!, fixture.Settings, fixture.Keys)
        {
            Selected = new() { Name = "Uses it", PostProcessingMode = 1, PostProcessingProvider = $"custom:{endpoint.Id:D}" },
        };
        Check(modes.CustomEndpointName == "Mine", "the mode editor did not load its endpoint");
        fixture.Store.Update(endpoint.Id, "Renamed", Url, "m2", null);
        modes.ReloadCustomEndpoint();
        Check(modes is { CustomEndpointName: "Renamed", CustomEndpointModel: "m2" }, "the mode editor kept the old endpoint");
        fixture.Store.Delete(endpoint.Id);
        modes.ReloadCustomEndpoint();
        Check(modes is { CustomEndpointName: "", CustomEndpointUrl: "", PostProcessingProvider: "custom" }
            && modes.CaptureEditorState().CustomEndpointId is null
            && modes.Selected!.PostProcessingProvider == $"custom:{endpoint.Id:D}",
            "the mode editor would bring a deleted endpoint back");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Custom endpoints: " + message);
    }

    private sealed class Fixture
    {
        private const string FilePath = "/test/settings.json";
        public FaultyFiles Files { get; } = new();
        public FaultyKeys Keys { get; } = new();
        public PortableSettingsService Settings { get; }
        public CustomEndpointStore Store { get; }
        public int ChangedCount { get; private set; }

        public Fixture()
        {
            Settings = new PortableSettingsService(Files, FilePath);
            Store = new CustomEndpointStore(Settings, Keys);
            Store.Changed += (_, _) => ChangedCount++;
        }

        public void Repair()
        {
            Files.FailWrites = false;
            Files.OnFail = Keys.OnFail = null;
            Keys.FailRead = Keys.FailWrite = Keys.FailDelete = false;
            Keys.DropOnNextWrite = Keys.StoreThenFailNextWrite = false;
        }

        public string? Key(Guid id) => Keys.Peek($"CustomEndpoint_{id:D}");

        public PortableCustomPostProcessingEndpoint[] Saved()
        {
            var reread = new PortableSettingsService(Files, FilePath);
            Check(reread.Load().IsSuccess, "the settings file could not be read back");
            return reread.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", [])!;
        }

        public void CheckUnchanged(
            IReadOnlyList<PortableCustomPostProcessingEndpoint> expected, int keys, string what, int? changed = null)
        {
            Check(Store.List().SequenceEqual(expected), what + " left a change in memory");
            Check(Saved().SequenceEqual(expected), what + " left a change on disk");
            Check(Keys.Count == keys, $"{what} left {Keys.Count} keys, not {keys}");
            if (changed is { } count) Check(ChangedCount == count, $"{what}: {ChangedCount} change events, not {count}");
        }
    }

    private sealed class FaultyFiles : IPrivateFileService
    {
        private readonly MemoryPrivateFiles _inner = new();
        public bool FailWrites { get; set; }
        /// <summary>Runs on a simulated failure, to break the other store before the undo.</summary>
        public Action? OnFail { get; set; }
        public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
        {
            if (!FailWrites) return _inner.WriteAllBytesAtomically(path, contents);
            OnFail?.Invoke();
            return PlatformResult.Failure("test.write_failed", "simulated");
        }
        public PlatformResult WriteAllTextAtomically(string path, string contents)
            => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));
        public PlatformResult<byte[]?> ReadAllBytes(string path) => _inner.ReadAllBytes(path);
        public PlatformResult<string?> ReadAllText(string path) => _inner.ReadAllText(path);
        public PlatformResult Delete(string path) => _inner.Delete(path);
        public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => _inner.IsRestrictedToCurrentUser(path);
    }

    private sealed class FaultyKeys : ICredentialStore
    {
        private readonly Dictionary<string, byte[]> _values = [];
        public bool FailRead { get; set; }
        public bool FailWrite { get; set; }
        public bool FailDelete { get; set; }
        public bool Throws { get; set; }
        /// <summary>The next write removes the old value and then fails, as a delete-then-add backend can.</summary>
        public bool DropOnNextWrite { get; set; }
        /// <summary>The next write stores the value and then fails, as a timeout can.</summary>
        public bool StoreThenFailNextWrite { get; set; }
        /// <summary>As in <see cref="FaultyFiles.OnFail"/>.</summary>
        public Action? OnFail { get; set; }
        public int Writes { get; private set; }
        public int Count => _values.Count;
        public string? Peek(string account) => _values.TryGetValue(account, out var value) ? Encoding.UTF8.GetString(value) : null;

        private PlatformResult Fail()
        {
            OnFail?.Invoke();
            return Throws ? throw new InvalidOperationException("simulated") : PlatformResult.Failure("test.failed", "simulated");
        }

        public PlatformResult<byte[]?> Read(string resource, string account) => FailRead
            ? PlatformResult<byte[]?>.Failure("test.failed", "simulated")
            : PlatformResult<byte[]?>.Success(_values.TryGetValue(account, out var value) ? value.ToArray() : null);

        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
        {
            if (FailWrite) return Fail();
            if (DropOnNextWrite)
            {
                DropOnNextWrite = false;
                _values.Remove(account);
                return Fail();
            }
            Writes++;
            _values[account] = value.ToArray();
            if (StoreThenFailNextWrite)
            {
                StoreThenFailNextWrite = false;
                return Fail();
            }
            return PlatformResult.Success();
        }

        public PlatformResult Delete(string resource, string account)
        {
            if (FailDelete) return Fail();
            _values.Remove(account);
            return PlatformResult.Success();
        }
    }
}
