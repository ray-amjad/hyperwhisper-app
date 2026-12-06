using HyperWhisper.Services;

// Console harness for LocalModelLoadActivity and the overlay's status resolver
// (Windows side of macOS #3151). Prints PASS/FAIL per check and "x/y tests
// passed"; exits 1 on any failure.

var failures = 0;
var checks = 0;

Check("idle: not loading, overlay reads Transcribing", () =>
{
    var activity = new LocalModelLoadActivity();
    Assert(!activity.IsLoading, "a fresh ledger reports a load");
    Assert(Key(activity.IsLoading) == "recording.state.transcribing", "idle did not resolve to transcribing");
});

Check("begin: loading, overlay reads Loading model; end clears it", () =>
{
    var activity = new LocalModelLoadActivity();
    var token = activity.Begin("parakeet");
    Assert(activity.IsLoading, "begin did not mark a load");
    Assert(Key(activity.IsLoading) == "recording.state.loadingModel", "a load did not resolve to loadingModel");
    activity.End(token);
    Assert(!activity.IsLoading, "end did not clear the load");
});

Check("two loads: stays loading until both end", () =>
{
    var activity = new LocalModelLoadActivity();
    var a = activity.Begin("parakeet");
    var b = activity.Begin("parakeet");
    Assert(a != b, "two loads of one model got the same token");
    activity.End(a);
    Assert(activity.IsLoading, "ending one load cleared the other");
    activity.End(b);
    Assert(!activity.IsLoading, "ending both left a load");
});

Check("duplicated end is ignored and raises no change", () =>
{
    var activity = new LocalModelLoadActivity();
    var changes = 0;
    activity.Changed += (_, _) => changes++;
    var token = activity.Begin("parakeet");
    activity.End(token);
    activity.End(token);
    Assert(changes == 2, $"expected 2 changes (begin, end), got {changes}");
    var other = activity.Begin("parakeet");
    activity.End(token);
    Assert(activity.IsLoading, "a stale token closed a newer load");
    activity.End(other);
});

Check("Changed sees the new state when it fires", () =>
{
    var activity = new LocalModelLoadActivity();
    var seen = new List<bool>();
    activity.Changed += (_, _) => seen.Add(activity.IsLoading);
    var token = activity.Begin("parakeet");
    activity.End(token);
    Assert(seen.SequenceEqual(new[] { true, false }), $"saw [{string.Join(",", seen)}]");
});

Check("concurrent begin/end from many threads ends idle", () =>
{
    var activity = new LocalModelLoadActivity();
    Parallel.For(0, 10_000, _ =>
    {
        var t = activity.Begin("parakeet");
        activity.End(t);
    });
    Assert(!activity.IsLoading, "a racing begin/end pair leaked a load");
});

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;

static string Key(bool loading) =>
    RecordingOverlayLoadingStatusResolver.LocalizationKey(RecordingOverlayLoadingStatusResolver.Resolve(loading));

void Check(string name, Action body)
{
    checks++;
    try { body(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures++; Console.WriteLine($"FAIL {name}: {ex.Message}"); }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
