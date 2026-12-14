using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using HyperWhisper.Models;
using HyperWhisper.Utilities;
// Aliased, not imported: HyperWhisper.SharedCore also declares
// CloudTranscriptionProvider, which would clash with HyperWhisper.Models.
using PortableLiveGiveUpReason = HyperWhisper.SharedCore.PortableLiveGiveUpReason;
using PortableLiveReconnectAction = HyperWhisper.SharedCore.PortableLiveReconnectAction;
using PortableLiveReconnectActionKind = HyperWhisper.SharedCore.PortableLiveReconnectActionKind;

namespace HyperWhisper.Services.Streaming;

// The reconnect loop. Every decision in it - whether a drop reconnects, the wait before each
// attempt, when the attempts or the no-transcript budget run out, and whether a failed attempt
// was a refused upgrade - is the shared core's (_reconnect, hw_net::live::LiveReconnect). This
// file keeps the socket, the timer, the state transitions and the wording.
public sealed partial class StreamingTranscriptionClient
{
    private async Task<bool> TryReconnectAsync(CancellationToken cancellationToken)
    {
        var uri = _strategy.BuildWebSocketUri(_config);
        if (uri == null)
            return false;

        // A session StopAsync is already ending gets no "connection was lost" error: the core
        // answers Quiet for it.
        var action = _reconnect.OnDrop(
            Environment.TickCount64,
            closeCode: null,
            upgradeStatus: null,
            ending: IsEndingReconnect(cancellationToken));
        if (action.Kind == PortableLiveReconnectActionKind.Quiet)
            return false;

        if (action.Kind == PortableLiveReconnectActionKind.Fail)
        {
            // Issue #2784: a server that accepts every upgrade and then drops it would otherwise
            // get a fresh round of attempts after each reconnect, forever.
            if (action.Reason == PortableLiveGiveUpReason.NoTranscript)
            {
                LoggingService.Warn(
                    $"StreamingTranscriptionClient: not reconnecting - {_reconnect.ReconnectsWithoutTranscript} reconnects with no transcript frame " +
                    $"for {_strategy.TranscriptionProviderLabel}");
            }

            GiveUpReconnect();
            return false;
        }

        ChangeState(StreamingConnectionState.Reconnecting);
        SentryService.AddBreadcrumb(
            "streaming_reconnect_started",
            "audio.streaming",
            data: new Dictionary<string, string> { ["provider"] = _strategy.TranscriptionProviderLabel });

        while (action.Kind == PortableLiveReconnectActionKind.Reconnect)
        {
            if (IsEndingReconnect(cancellationToken))
                return false;

            var attempt = (int)action.Attempt;
            ClientWebSocket? webSocket = null;

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(action.DelayMs), cancellationToken);

                webSocket = new ClientWebSocket();
                return await AdoptReconnectedSocketAsync(webSocket, uri, attempt, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Same ownership rule as HandleFailedReconnectAttempt: a socket this attempt
                // built and never adopted has no other reference to release it.
                if (webSocket != null && !ReferenceEquals(webSocket, _webSocket))
                    webSocket.Dispose();
                return false;
            }
            catch (Exception ex)
            {
                action = HandleFailedReconnectAttempt(webSocket, attempt, ex);
                if (action.Reason == PortableLiveGiveUpReason.UpgradeRefused)
                    return false;
            }
        }

        GiveUpReconnect();
        return false;
    }

    private bool IsEndingReconnect(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ||
        State is StreamingConnectionState.Disconnecting or StreamingConnectionState.Idle;

    private async Task<bool> AdoptReconnectedSocketAsync(ClientWebSocket webSocket, Uri uri, int attempt, CancellationToken cancellationToken)
    {
        _strategy.ConfigureWebSocket(webSocket, _config);
        webSocket.Options.CollectHttpResponseDetails = true;
        await webSocket.ConnectAsync(uri, cancellationToken);

        _webSocket?.Dispose();
        _webSocket = webSocket;
        await SendStartMessagesAsync(cancellationToken);

        var reconnectedState = _strategy.SessionStartsOnWebSocketOpen
            ? StreamingConnectionState.Streaming
            : StreamingConnectionState.Ready;

        // Same race as StartAsync's Connecting -> Streaming transition: something else
        // (e.g. StopAsync moving to Disconnecting, or a concurrent terminal close) can
        // land between the awaits above and here. TryChangeState only commits if we're
        // still in the state this branch expects, and reports whether it landed.
        if (!TryChangeState(StreamingConnectionState.Reconnecting, reconnectedState))
        {
            LoggingService.Warn(
                $"StreamingTranscriptionClient: reconnect raced into {State} instead of {reconnectedState} for {_strategy.TranscriptionProviderLabel}");
            return false;
        }

        SentryService.AddBreadcrumb(
            "streaming_reconnect_succeeded",
            "audio.streaming",
            data: new Dictionary<string, string>
            {
                ["provider"] = _strategy.TranscriptionProviderLabel,
                ["attempt"] = attempt.ToString()
            });
        _reconnect.OnConnected(Environment.TickCount64);
        LoggingService.Info(
            $"StreamingTranscriptionClient: reconnect succeeded on attempt {attempt} " +
            $"({_reconnect.ReconnectsWithoutTranscript} in a row with no transcript frame)");
        return true;
    }

    // One failed attempt: log it, release the socket it built, and ask the core what comes next.
    // A refused upgrade ends the reconnect here with that refusal as the error.
    private PortableLiveReconnectAction HandleFailedReconnectAttempt(ClientWebSocket? webSocket, int attempt, Exception ex)
    {
        LoggingService.Warn($"StreamingTranscriptionClient: reconnect attempt {attempt} failed - {ex.Message}");

        var refusal = TerminalUpgradeMessage(webSocket);
        int? upgradeStatus = webSocket == null ? null : (int)webSocket.HttpStatusCode;

        // Release the socket this attempt built, unless the attempt got
        // far enough to adopt it as _webSocket (ConnectAsync succeeded
        // and SendStartMessagesAsync then threw). Disposing it in that
        // case would hand the next attempt, or StopAsync, a dead socket.
        if (webSocket != null && !ReferenceEquals(webSocket, _webSocket))
            webSocket.Dispose();

        // Not "ending" even mid-stop: the loop's own top-of-attempt check is what ends a
        // reconnect StopAsync raced, exactly as before the decision moved into the core.
        var next = _reconnect.OnAttemptFailed(upgradeStatus, ending: false);

        // A balance that ran out mid-session refuses every reconnect the
        // same way, so the remaining attempts are two more seconds spent
        // waiting for an answer that cannot change — ending on
        // "connection was lost", which sends the user to look at their
        // network. Stop on the first refusal and name it instead.
        if (next.Reason == PortableLiveGiveUpReason.UpgradeRefused && refusal != null)
        {
            LoggingService.Warn($"StreamingTranscriptionClient: reconnect refused outright - {refusal}");
            Raise(ErrorReceived, refusal);
            _sessionStartedTcs?.TrySetException(new InvalidOperationException(refusal));
            TryChangeStateUnless(
                StreamingConnectionState.Error,
                StreamingConnectionState.Disconnecting,
                StreamingConnectionState.Idle);
        }

        return next;
    }

    // Every attempt failed without a refusal, or the no-transcript reconnect budget ran out:
    // the connection is lost for good.
    private void GiveUpReconnect()
    {
        SentryService.AddBreadcrumb(
            "streaming_reconnect_failed",
            "audio.streaming",
            data: new Dictionary<string, string> { ["provider"] = _strategy.TranscriptionProviderLabel });
        Raise(ErrorReceived, "Streaming connection was lost and could not be restored.");
        _sessionStartedTcs?.TrySetException(new InvalidOperationException("Streaming connection was lost and could not be restored."));

        // TryReconnectAsync's per-attempt loop only checks Disconnecting/Idle at the top of each iteration -
        // StopAsync can still win the race in the gap between the last attempt and here.
        TryChangeStateUnless(
            StreamingConnectionState.Error,
            StreamingConnectionState.Disconnecting,
            StreamingConnectionState.Idle);
    }
}
