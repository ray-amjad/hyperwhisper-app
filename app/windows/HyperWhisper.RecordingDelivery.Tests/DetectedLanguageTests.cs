using System.Text;
using HyperWhisper.Services.Transcription;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class DetectedLanguageTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("detected language: read from the response, and null when the server names none", () =>
        {
            foreach (var (body, expected) in new (string, string?)[]
            {
                ("""{"text":"um hello","language":"en"}""", "en"),
                ("""{"text":"hallo","language":" de "}""", "de"),
                ("""{"text":"hello","language":""}""", null),
                ("""{"text":"hello","language":null}""", null),
                ("""{"text":"hello","language":7}""", null),
                ("""{"text":"hello"}""", null),
                ("""["en"]""", null),
                ("not json", null),
                ("", null),
            })
            {
                Equal(expected, DetectedLanguage.FromResponseBody(Encoding.UTF8.GetBytes(body)), body);
            }
        });
    }
}
