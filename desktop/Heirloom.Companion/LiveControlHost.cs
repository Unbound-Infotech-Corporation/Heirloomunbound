using System.IO;
using System.Windows.Threading;
using Heirloom.BoxCore;

namespace Heirloom.Companion;

/// <summary>
/// Runs a Live Control session on this PC. The latest frame and the latest
/// audio chunk stay in memory and are replaced, never written.
/// </summary>
internal sealed class LiveControlHost : IDisposable
{
    private readonly CompanionStore _store;
    private readonly Dispatcher _dispatcher;
    private readonly WindowsLiveDesktop _desktop = new();
    private readonly WindowsLiveCapture _capture = new();
    private readonly LiveControlOverlay _overlay = new();
    private readonly LiveSession _session;
    private PhysicalInputHook? _hook;
    private CancellationTokenSource? _loop;
    private byte[]? _latestFrame;
    private readonly object _audio = new();
    private MemoryStream? _pcm;
    private bool _spoke;
    private DateTime _lastPost = DateTime.MinValue;
    private string _partial = "";

    public LiveControlHost(CompanionStore store, Dispatcher dispatcher)
    {
        _store = store;
        _dispatcher = dispatcher;
        _session = new LiveSession(_desktop, SafetyContext.LiveOn);
    }

    public LiveSession Session => _session;

    public bool IsOn { get; private set; }

    public string Backend => _capture.Backend;

    public event Action? Changed;

    public void Toggle()
    {
        if (IsOn)
        {
            Stop();
            return;
        }

        IsOn = true;
        _capture.Start(LiveSpeeds.For(_session.Speed).Dwell);
        _hook = new PhysicalInputHook(OnInput);
        _hook.Install();
        _dispatcher.Invoke(() =>
        {
            _overlay.Cover();
            _overlay.Show();
        });
        _loop = new CancellationTokenSource();
        _ = Task.Run(() => WatchAsync(_loop.Token));
        Raise();
    }

    public void SetSpeed(LiveSpeed speed)
    {
        _session.UseSpeed(speed);
        Raise();
    }

    public void SetTeach(bool teach)
    {
        _session.UseTeach(teach);
        Raise();
    }

    public void Partial(string text)
    {
        if (!IsOn || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _session.Hear(text.Trim(), ended: false, DateTimeOffset.Now);
        Raise();
    }

    public void Submit(string text)
    {
        if (!IsOn || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _session.Hear(text.Trim(), ended: true, DateTimeOffset.Now);
        Raise();
    }

    public void Approve()
    {
        _session.Approve(DateTimeOffset.Now);
        Raise();
    }

    public void Pause()
    {
        _session.Pause();
        Raise();
    }

    public void Hotkey()
    {
        if (!IsOn)
        {
            return;
        }

        _session.Hotkey();
        if (_session.Phase == LivePhase.Stopped)
        {
            Stop();
            return;
        }

        Raise();
    }

    public void Resume()
    {
        _session.Resume(DateTimeOffset.Now);
        Raise();
    }

    public void OnPcm(byte[] pcm)
    {
        if (!IsOn || pcm.Length == 0)
        {
            return;
        }

        var speech = VoiceActivity.IsSpeech(pcm);
        byte[]? post = null;
        var ended = false;
        lock (_audio)
        {
            if (!speech)
            {
                if (_spoke)
                {
                    _spoke = false;
                    post = TakeLocked();
                    ended = true;
                }
            }
            else
            {
                _spoke = true;
                _pcm ??= new MemoryStream();
                _pcm.Write(pcm, 0, pcm.Length);
                if (_pcm.Length > 256 * 1024)
                {
                    _pcm.SetLength(0);
                }

                if (DateTime.UtcNow - _lastPost > TimeSpan.FromMilliseconds(700))
                {
                    _lastPost = DateTime.UtcNow;
                    post = _pcm.ToArray();
                    _pcm.SetLength(0);
                }
            }
        }

        if (post is { Length: > 0 })
        {
            _ = HearAsync(post, ended);
        }
    }

    public void EndUtterance()
    {
        byte[]? tail;
        lock (_audio)
        {
            tail = TakeLocked();
            _spoke = false;
        }

        if (tail is { Length: > 0 })
        {
            _ = HearAsync(tail, true);
        }
        else if (_partial.Length > 0)
        {
            _dispatcher.Invoke(() =>
            {
                _session.Hear(_partial, ended: true, DateTimeOffset.Now);
                Raise();
            });
        }
    }

    public void Dispose()
    {
        Stop();
        _overlay.Close();
    }

    private void Stop()
    {
        IsOn = false;
        _loop?.Cancel();
        _loop = null;
        _hook?.Dispose();
        _hook = null;
        _capture.Stop();
        _latestFrame = null;
        lock (_audio)
        {
            _pcm?.Dispose();
            _pcm = null;
        }

        _dispatcher.Invoke(() =>
        {
            if (_overlay.IsVisible)
            {
                _overlay.Hide();
            }
        });
        Raise();
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        byte[]? previous = null;
        var lastEmit = DateTimeOffset.MinValue;
        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = _capture.Grab();
            var now = DateTimeOffset.Now;
            if (frame is { Length: > 0 })
            {
                var choice = FrameDiff.Consider(previous ?? [], frame, _session.Speed, now - lastEmit, previous is not null);
                if (choice.Emit)
                {
                    previous = frame;
                    _latestFrame = frame;
                    lastEmit = now;
                    _ = DescribeAsync(frame);
                }
            }

            var wait = TimeSpan.FromSeconds(1.0 / Math.Max(1, LiveSpeeds.For(_session.Speed).IdleFps));
            try
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task DescribeAsync(byte[] frame)
    {
        try
        {
            var token = _store.Session() ?? "";
            if (token.Length == 0)
            {
                return;
            }

            var reply = await BoxClient.ExchangeBytesAsync(
                _store.BoxUrl, _store.Pin, _store.CaPem, token,
                "/api/clone-assistant/live/see", frame, "application/octet-stream").ConfigureAwait(false);
            if (reply.Status == 200 && reply.Text is not null)
            {
                _dispatcher.Invoke(Raise);
            }
        }
        catch
        {
            // The frame is dropped. It is not written.
        }
        finally
        {
            _latestFrame = null;
        }
    }

    private async Task HearAsync(byte[] pcm, bool ended)
    {
        try
        {
            var token = _store.Session() ?? "";
            if (token.Length == 0)
            {
                return;
            }

            var reply = await BoxClient.ExchangeBytesAsync(
                _store.BoxUrl, _store.Pin, _store.CaPem, token,
                "/api/clone-assistant/live/hear", pcm, "application/octet-stream").ConfigureAwait(false);
            if (reply.Status != 200 || reply.Text is null)
            {
                return;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(reply.Text);
            var text = doc.RootElement.TryGetProperty("partial", out var partial) ? partial.GetString() ?? "" : "";
            if (text.Length == 0)
            {
                return;
            }

            _partial = text;
            _dispatcher.Invoke(() =>
            {
                _session.Hear(text, ended, DateTimeOffset.Now);
                Raise();
            });
        }
        catch
        {
            // Audio is dropped. It is not written.
        }
    }

    private byte[]? TakeLocked()
    {
        if (_pcm is null || _pcm.Length == 0)
        {
            return null;
        }

        var bytes = _pcm.ToArray();
        _pcm.SetLength(0);
        return bytes;
    }

    private void OnInput(InputDevice device, int flags)
    {
        if (!InputOrigin.IsPhysical(device, flags))
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            _session.NoteInput(device, flags);
            Raise();
        });
    }

    private void Raise() => Changed?.Invoke();
}
