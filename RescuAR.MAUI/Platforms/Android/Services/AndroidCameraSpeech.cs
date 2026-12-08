using Android.Media;
using Android.Speech.Tts;
using NativeTextToSpeech = Android.Speech.Tts.TextToSpeech;

namespace RescuAR.MAUI.Platforms.Android.Services;

/// <summary>One Android speaker for Camera turn and arrival utterances.</summary>
internal static class AndroidCameraSpeech
{
    private static readonly TimeSpan initializationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan playbackTimeout = TimeSpan.FromSeconds(20);
    private static readonly SemaphoreSlim speaker = new(1, 1);
    private static Engine? engine;

    public static Task SpeakAsync(string text, string utteranceId, CancellationToken cancellationToken,
        Action<string, string?>? report = null, Func<Task<bool>>? stillEligible = null) =>
        Task.Run(() => SpeakCoreAsync(text, utteranceId, cancellationToken, report, stillEligible));

    private static async Task SpeakCoreAsync(string text, string utteranceId, CancellationToken cancellationToken,
        Action<string, string?>? report, Func<Task<bool>>? stillEligible)
    {
        bool entered = false;
        string stage = "waiting_for_speaker";
        try
        {
            await speaker.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            cancellationToken.ThrowIfCancellationRequested();
            stage = "initialization";
            engine ??= new();
            if (!await engine.InitializeAsync(cancellationToken).ConfigureAwait(false))
            {
                ReleaseEngine();
                report?.Invoke("error", "engine_initialization_failed");
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            stage = "eligibility_check";
            if (stillEligible is not null && !await stillEligible().WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                report?.Invoke("cancelled", "eligibility_expired_before_queue");
                return;
            }

            stage = "playback";
            var outcome = await engine.PlayAsync(text, utteranceId, cancellationToken, report).ConfigureAwait(false);
            report?.Invoke(outcome.Phase, outcome.Detail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            report?.Invoke("cancelled", stage);
        }
        catch (TimeoutException)
        {
            ReleaseEngine();
            report?.Invoke("error", stage + "_timeout");
        }
        catch (Exception exception)
        {
            if (entered) ReleaseEngine();
            report?.Invoke("error", stage + "_" + exception.GetType().Name);
        }
        finally
        {
            if (entered) speaker.Release();
        }
    }

    private static void ReleaseEngine()
    {
        var previous = engine;
        engine = null;
        try { previous?.Dispose(); }
        catch (Exception exception)
        {
            global::Android.Util.Log.Warn("RescuAR-SafeZone", $"Camera speech shutdown failed: {exception.GetType().Name}.");
        }
    }

    private readonly record struct Outcome(string Phase, string? Detail = null);

    private sealed class Engine : IDisposable
    {
        private readonly InitListener init = new();
        private readonly ProgressListener listener = new();
        private readonly NativeTextToSpeech speech;
        private bool initialized;

        public Engine() => speech = new(global::Android.App.Application.Context, init);

        public async Task<bool> InitializeAsync(CancellationToken cancellationToken)
        {
            if (initialized) return true;
            if (!await init.Ready.Task.WaitAsync(initializationTimeout, cancellationToken).ConfigureAwait(false) ||
                speech.SetOnUtteranceProgressListener(listener) != OperationResult.Success)
                return false;

            using var builder = new AudioAttributes.Builder();
            builder.SetUsage(AudioUsageKind.AssistanceNavigationGuidance);
            builder.SetContentType(AudioContentType.Speech);
            using var attributes = builder.Build();
            speech.SetAudioAttributes(attributes);
            initialized = true;
            return true;
        }

        public async Task<Outcome> PlayAsync(string text, string id, CancellationToken token,
            Action<string, string?>? report)
        {
            var request = new Utterance(id, report);
            listener.Active = request;
            bool finished = false;
            try
            {
                token.ThrowIfCancellationRequested();
#pragma warning disable CS0618
                var status = speech.Speak(text, QueueMode.Flush, null, id);
#pragma warning restore CS0618
                if (status != OperationResult.Success)
                    return new("error", "queue_rejected_" + (int)status);
                request.Queued();
                var outcome = await request.Completion.Task.WaitAsync(playbackTimeout, token).ConfigureAwait(false);
                finished = true;
                return outcome;
            }
            finally
            {
                request.Close();
                listener.Active = null;
                if (!finished) speech.Stop();
            }
        }

        public void Dispose()
        {
            try { speech.Shutdown(); }
            finally
            {
                speech.Dispose();
                listener.Dispose();
                init.Dispose();
            }
        }
    }

    private sealed class InitListener : Java.Lang.Object, NativeTextToSpeech.IOnInitListener
    {
        public readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnInit(OperationResult status) => Ready.TrySetResult(status == OperationResult.Success);
    }

    private sealed class ProgressListener : UtteranceProgressListener
    {
        public volatile Utterance? Active;

        public override void OnStart(string? utteranceId)
        {
            if (Active is { } request && request.Id == utteranceId) request.Start();
        }

        public override void OnDone(string? utteranceId) => Finish(utteranceId, new("completed"));

        [Obsolete("Android may call this legacy callback without an error code.")]
        public override void OnError(string? utteranceId) => Finish(utteranceId, new("error", "android_engine_error"));

        public override void OnError(string? utteranceId, TextToSpeechError errorCode) =>
            Finish(utteranceId, new("error", "android_engine_" + (int)errorCode));

        public override void OnStop(string? utteranceId, bool interrupted) =>
            Finish(utteranceId, new("cancelled", interrupted ? "engine_interrupted" : "engine_flushed"));

        private void Finish(string? utteranceId, Outcome outcome)
        {
            if (Active is { } request && request.Id == utteranceId) request.Finish(outcome);
        }
    }

    private sealed class Utterance(string id, Action<string, string?>? report)
    {
        private readonly object sync = new();
        private bool queued;
        private bool started;
        private bool closed;
        public string Id => id;
        public readonly TaskCompletionSource<Outcome> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Queued()
        {
            lock (sync)
            {
                queued = true;
                report?.Invoke("queued", "android_queue_accepted");
                if (started) report?.Invoke("started", "android_on_start");
            }
        }

        public void Start()
        {
            lock (sync)
            {
                if (closed || started) return;
                started = true;
                if (queued) report?.Invoke("started", "android_on_start");
            }
        }

        public void Finish(Outcome outcome)
        {
            lock (sync)
            {
                if (closed) return;
                closed = true;
                Completion.TrySetResult(outcome);
            }
        }

        public void Close()
        {
            lock (sync) closed = true;
        }
    }
}
