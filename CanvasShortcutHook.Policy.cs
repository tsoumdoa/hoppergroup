using System;
using System.Linq;
using System.Windows.Forms;
#if REAL_WINFORMS
using HostEvents = HopperGroup.TestHostEvents;
#else
using HostEvents = Rhino.RhinoApp;
#endif

namespace Hopper.CanvasInput
{
    internal sealed partial class CanvasShortcutHook
    {
        // HopperDraw marks commands consumed before WinForms delivers KeyDown.
        // Cancel pending GG as well as a first tap, without replaying the key.
        private const int ClaimedKeyDown = 0x10000 | KeyDown;
        private static readonly int DrawingActive = Environment.OSVersion.Platform == PlatformID.Win32NT
            ? RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1") : 0;

        private void ObserveKey(Keys key, int message)
        {
            if (message == ClaimedKeyDown)
            {
                Reset();
                foreach (var registration in _registrations.ToArray())
                    registration.Dispatch(Keys.Escape, true);
                return;
            }
            // Preview, keydown and keyup all report the same physical key.
            // Only FindOwner needs the menu walk and document selection query.
            if (key != Keys.G || !ObservedKeyInScope(message))
                Reset();
        }

        private Registration FindOwner(Keys key)
        {
            if (key != Keys.G) return null;
            // HopperDraw's multipoint tools can be active between GH interactions.
            if (DrawingActive != 0 && SendMessage(Handle, DrawingActive, IntPtr.Zero, IntPtr.Zero) == new IntPtr(1))
                return null;
            if (_pressedOwner != null && _pressedKey == key) return _pressedOwner;
            return _registrations.FirstOrDefault(registration => registration.Eligible(key));
        }

        private void ResetForKeyUp(Keys key)
        {
            if (key != Keys.G) Reset();
        }
    }
}

namespace HopperGroup
{
    internal sealed partial class GroupMembershipManager
    {
        private bool _hostEscapeSubscribed;
        private volatile bool _peerClaimedEscape;

        partial void PeerClaimedEscape()
        {
            // Invalidate earlier host notifications and ignore later ones in
            // the same dispatch. A subsequent Rhino-only Escape must still work.
            _groupGestureVersion++;
            _peerClaimedEscape = true;
            try { _canvas.BeginInvoke(new Action(() => _peerClaimedEscape = false)); }
            catch (InvalidOperationException) { _peerClaimedEscape = false; }
        }

        partial void ObserveHostEscape(bool subscribe)
        {
            _peerClaimedEscape = false;
            if (subscribe) _canvas.PreviewKeyDown += PreviewEscape;
            else _canvas.PreviewKeyDown -= PreviewEscape;
            if (subscribe == _hostEscapeSubscribed) return;
            try
            {
#if !REAL_WINFORMS
                if (subscribe && !Rhino.Runtime.HostUtils.RunningInRhino) return;
#endif
                if (subscribe) HostEvents.EscapeKeyPressed += OnHostEscape;
                else HostEvents.EscapeKeyPressed -= OnHostEscape;
                _hostEscapeSubscribed = subscribe;
            }
            catch (Exception ex) { ReportError("Host Escape", ex); }
        }

        private void PreviewEscape(object sender, PreviewKeyDownEventArgs e)
        {
            // Keep a dialog's CancelButton from taking a pending destination's
            // Escape. The normal canvas KeyDown still reaches other subscribers.
            if (e.KeyData == Keys.Escape && _shortcutObjectIds.Count > 0
                && IsCurrentCanvasDocument() && _canvas.Focused)
                e.IsInputKey = true;
        }

        private void OnHostEscape(object sender, EventArgs e)
        {
            // Rhino can consume Escape without producing any WinForms message.
            var canvas = _canvas;
            var version = _groupGestureVersion;
            if (_peerClaimedEscape || canvas == null || !canvas.IsHandleCreated) return;
            void Cancel()
            {
                // A queued Escape from the host must not cancel a newer GG.
                if (_groupGestureVersion != version || _canvas != canvas
                    || !IsCurrentCanvasDocument() || !canvas.Focused) return;
                ResetGroupTaps();
                if (_shortcutObjectIds.Count == 0) return;
                CancelShortcut("Add to group cancelled");
                _owner?.ScheduleOutputRefresh();
            }
            // A host callback may precede KeyDown. Let a canvas peer claim
            // the same Escape before falling back to Rhino-only cancellation.
            try { canvas.BeginInvoke(new Action(() => Guard("Host Escape", Cancel))); }
            catch (InvalidOperationException) { /* The host destroyed the handle. */ }
        }
    }
}
