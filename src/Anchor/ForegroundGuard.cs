using System.Windows.Threading;
using Anchor.Core;

namespace Anchor;

/// <summary>
/// Samples the foreground application a few times per second, attributes active seconds,
/// and raises (or clears) the full-screen boundary when a rule decides "blocked".
/// </summary>
public sealed class ForegroundGuard : IDisposable
{
    private readonly AnchorService _service;
    private readonly OverlayWindow _overlay;
    private readonly DispatcherTimer _timer;
    private DateTime _lastTick;
    private double _carry;
    private string? _blockedTarget;
    private bool _disposed;

    public ForegroundGuard(AnchorService service, OverlayWindow overlay, App app)
    {
        _service = service;
        _overlay = overlay;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        _lastTick = DateTime.Now;
        _timer.Start();
    }

    private void Tick()
    {
        if (_disposed) return;
        try
        {
            var now = DateTime.Now;
            var elapsed = Math.Clamp((now - _lastTick).TotalSeconds, 0, 1.5);
            _lastTick = now;

            var info = ForegroundInspector.Capture();
            if (info is null) return;
            // Our own dashboard / overlay is never counted or judged as a blocked app.
            if (info.ProcessName.Equals("Anchor.exe", StringComparison.OrdinalIgnoreCase)) return;

            var idle = ForegroundInspector.GetIdleSeconds() >= _service.ProcessIdleThresholdSeconds;
            var whole = 0;
            if (!idle)
            {
                _carry += elapsed;
                if (_carry >= 1.0)
                {
                    whole = (int)_carry;
                    _carry -= whole;
                }
            }
            else
            {
                _carry = 0;
            }

            var decision = _service.RecordAppTick(info.ProcessName, whole);
            if (!decision.Allowed)
            {
                if (_blockedTarget is not null && _blockedTarget != decision.Target)
                    _service.NoteBlockState(_blockedTarget, false);
                _service.NoteBlockState(decision.Target, true);
                if (_blockedTarget != decision.Target)
                {
                    AppLog.Write($"blocked {decision.Target} ({decision.Code})");
                    _blockedTarget = decision.Target;
                }
                ForegroundInspector.Minimize(info.Hwnd);
                _overlay.ShowFor(decision);
            }
            else
            {
                if (_blockedTarget is not null)
                {
                    _service.NoteBlockState(_blockedTarget, false);
                    _blockedTarget = null;
                }
                if (_overlay.IsVisible) _overlay.HideOverlay();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("guard tick failed: " + ex);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }
}
