using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Grasshopper;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Hopper.CanvasInput;
using HopperGroup;

namespace HopperGroup
{
    internal static class TestHostEvents
    {
        internal static event EventHandler EscapeKeyPressed;
        internal static void Escape() => EscapeKeyPressed?.Invoke(null, EventArgs.Empty);
    }
}

internal static class Program
{
    private const int KeyDown = 0x100, KeyUp = 0x101, Character = 0x102;
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint mode);
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] state);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
    private static int _failures;

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        using var form = new Form { KeyPreview = true, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new Point(-10000, -10000), Size = new Size(500, 300) };
        form.Shown += (_, _) => form.BeginInvoke((Action)(() =>
        {
            RunTests(form);
            form.Close();
        }));
        Application.Run(form);
        Console.WriteLine($"Failed: {_failures}");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(Form form, string name, Action<Fixture> test)
    {
        try
        {
            using var fixture = new Fixture(form);
            test(fixture);
            Console.WriteLine("PASS " + name);
        }
        catch (Exception exception)
        {
            _failures++;
            Console.WriteLine("FAIL " + name + ": " + exception.Message);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static IntPtr KeyData(Keys key, bool up = false, bool repeat = false)
    {
        var value = 1L | ((long)MapVirtualKey((uint)key, 0) << 16);
        if (repeat || up) value |= 1L << 30;
        if (up) value |= 1L << 31;
        return new IntPtr(value);
    }

    private static void QueueTap(Control control, Keys key)
    {
        Assert(PostMessage(control.Handle, KeyDown, new IntPtr((int)key), KeyData(key)), "PostMessage down failed");
        Assert(PostMessage(control.Handle, KeyUp, new IntPtr((int)key), KeyData(key, up: true)), "PostMessage up failed");
    }

    private static void Tap(Control control, Keys key)
    {
        QueueTap(control, key);
        Application.DoEvents();
    }

    private static void RunTests(Form form)
    {
        Check(form, "Queued GG adds a component and selected locked group instantly in one undo", f =>
        {
            var anchor = new Obj(100); f.Document.Add(anchor);
            var group = new GH_Group(f.Document) { NickName = "Inputs [lock]" };
            group.AddObject(anchor.InstanceGuid); f.Document.Add(group); f.Document.Selection.Add(group);
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(group.ObjectIDs.Contains(f.Object.InstanceGuid) && f.Manager.ShortcutPrompt == ""
                && f.Manager.Status == "Last: +1 → 'Inputs [lock]'" && f.Manager.LastChangeCount == 1
                && f.Document.UndoServer.UndoNames.Count == 1 && f.Document.UndoServer.UndoNames[0] == "HopperGroup membership"
                && f.ForwardedKeys == 0 && f.Characters == 0, "native GG did not add instantly with normal undo and feedback");
        });
        Check(form, "Queued GG with only a selected group still arms", f =>
        {
            var group = new GH_Group(f.Document); group.AddObject(f.Object.InstanceGuid); f.Document.Add(group);
            f.Document.Selection.Clear(); f.Document.Selection.Add(group);
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Length > 0 && f.Document.UndoServer.UndoCount == 0,
                "group-only GG no longer arms");
        });
        Check(form, "Queued GG with two groups and a component still arms", f =>
        {
            var first = new GH_Group(f.Document); first.AddObject(f.Object.InstanceGuid); f.Document.Add(first);
            var second = new GH_Group(f.Document); f.Document.Add(second);
            f.Document.Selection.Add(first); f.Document.Selection.Add(second);
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Contains("Add 3 object(s)") && f.Document.UndoServer.UndoCount == 0,
                "ambiguous GG chose an instant target");
        });
        Check(form, "Queued instant GG reports already-member selections without arming", f =>
        {
            var group = new GH_Group(f.Document) { NickName = "Inputs" };
            group.AddObject(f.Object.InstanceGuid); f.Document.Add(group); f.Document.Selection.Add(group);
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(f.Manager.Status == "Already in 'Inputs'" && f.Manager.ShortcutPrompt == ""
                && f.Manager.LastChangeCount == 0 && f.Document.UndoServer.UndoCount == 0,
                "already-member GG armed or changed membership");
        });
        Check(form, "Plugin and component icons return the embedded 24x24 bitmap with independent lifetime", f =>
        {
            var info = new HopperGroupInfo();
            Assert(typeof(HopperGroupInfo).Assembly.GetManifestResourceInfo("HopperGroup.icon.png") != null,
                "plugin icon resource name is incorrect");
            using var icon = info.Icon;
            Assert(icon != null, "assembly icon is missing");
            Assert(icon.Width == 24 && icon.Height == 24, $"assembly icon size: expected 24x24, actual {icon.Width}x{icon.Height}");
            using var copy = new Bitmap(icon);
            Assert(copy.GetPixel(12, 12) == icon.GetPixel(12, 12), "bitmap cannot be used after its source stream closes");
            // The getter has returned and disposed its resource stream; the image must stay usable.
            using var componentIcon = new IconProbe().ComponentIcon;
            Assert(componentIcon != null, "component icon is missing");
            Assert(componentIcon.Width == 24 && componentIcon.Height == 24,
                $"component icon size: expected 24x24, actual {componentIcon.Width}x{componentIcon.Height}");
            for (var y = 0; y < 24; y += 6)
            {
                for (var x = 0; x < 24; x += 6)
                {
                    Assert(componentIcon.GetPixel(x, y) == icon.GetPixel(x, y),
                        $"component icon pixel ({x}, {y}): expected {icon.GetPixel(x, y)}, actual {componentIcon.GetPixel(x, y)}");
                }
            }
            using var componentCopy = new Bitmap(componentIcon);
            Assert(componentCopy.GetPixel(12, 12) == componentIcon.GetPixel(12, 12),
                "component bitmap cannot be copied after its source stream closes");
        });
        Check(form, "Plugin metadata has a stable nonempty assembly GUID", f =>
        {
            Assert(new HopperGroupInfo().Id != Guid.Empty && new HopperGroupInfo().Id == new HopperGroupInfo().Id,
                "assembly identity is missing or changes per instance");
        });
        foreach (var overComponent in new[] { false, true })
        {
            Check(form, $"Native GG resolves a locked inner destination over {(overComponent ? "a component" : "empty space")}", f =>
            {
                var member = new Obj(100); f.Document.Add(member);
                var child = new GH_Group(f.Document) { NickName = "Inputs [lock]" };
                child.AddObject(member.InstanceGuid); f.Document.Add(child);
                var far = new Obj(200); f.Document.Add(far);
                var parent = new GH_Group(f.Document); parent.AddObject(child.InstanceGuid);
                parent.AddObject(far.InstanceGuid); f.Document.Add(parent);
                QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
                f.Document.Selection.Clear(); if (overComponent) f.Document.Selection.Add(member);
                f.Canvas.Viewport.Zoom = 2; f.Canvas.Viewport.Offset = new PointF(10, 20);
                f.Canvas.ClickAt(overComponent ? new Point(220, 30) : new Point(208, 30));
                Assert(child.ObjectIDs.Contains(f.Object.InstanceGuid) && !parent.ObjectIDs.Contains(f.Object.InstanceGuid)
                    && f.Manager.ShortcutPrompt.Length == 0 && f.Document.UndoServer.UndoCount == 1,
                    "native GG did not resolve the clicked inner group");
            });
        }
        Check(form, "Queued GG uses an injected system double-click interval above 650ms", f =>
        {
            f.TapWindow = 1000;
            Tap(f.Canvas, Keys.G); f.Timestamp = System.Diagnostics.Stopwatch.Frequency * 8 / 10;
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0 && f.ForwardedKeys == 0 && f.Characters == 0,
                "native routing ignored the system tap window");
        });
        Check(form, "A lone queued G is consumed and a late next G starts a fresh gesture", f =>
        {
            f.TapWindow = 200;
            Tap(f.Canvas, Keys.G); f.Timestamp = System.Diagnostics.Stopwatch.Frequency;
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0 && f.ForwardedKeys == 0 && f.Characters == 0,
                "expired first tap was replayed or armed GG");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "next quick tap did not finish the new gesture");
        });
        Check(form, "Baseline KeyPreview consumes G before canvas KeyDown", f =>
        {
            f.Manager.Configure(null, f.Document, false, 1, false);
            Tap(f.Canvas, Keys.G);
            Assert(f.ForwardedKeys == 1 && f.Characters == 1, "baseline did not exercise editor/TranslateMessage routing");
        });
        Check(form, "Real queued GG consumes both editor keys and translated characters", f =>
        {
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Length > 0 && f.ForwardedKeys == 0 && f.Characters == 0,
                "GG failed or escaped to editor");
        });
        Check(form, "Queued G-H-G resets taps without leaking delayed G characters", f =>
        {
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.H); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Length == 0 && f.ForwardedKeys == 1 && f.Characters == 1,
                "foreign key completed GG or captured G characters leaked");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "fresh next tap failed");
        });
        Check(form, "Auto-repeat after a focus interruption never supplies a second tap", f =>
        {
            Tap(f.Canvas, Keys.G);
            using var editor = new TextBox(); form.Controls.Add(editor); editor.Focus(); f.Canvas.Focus();
            Assert(PostMessage(f.Canvas.Handle, KeyDown, new IntPtr((int)Keys.G), KeyData(Keys.G, repeat: true)), "repeat post failed");
            Assert(PostMessage(f.Canvas.Handle, KeyUp, new IntPtr((int)Keys.G), KeyData(Keys.G, up: true)), "keyup post failed");
            Application.DoEvents(); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a held repeat became a tap");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "fresh GG did not recover");
        });
        Check(form, "Text input focus preserves G typing", f =>
        {
            using var editor = new TextBox(); form.Controls.Add(editor); editor.Focus();
            Tap(editor, Keys.G);
            Assert(editor.Text == "g" && f.ForwardedKeys == 0 && f.Manager.ShortcutPrompt.Length == 0,
                "canvas hook stole editor input");
        });
        Check(form, "Ctrl-G remains available to the editor", f =>
        {
            var original = new byte[256]; Assert(GetKeyboardState(original), "GetKeyboardState failed");
            var modified = (byte[])original.Clone(); modified[(int)Keys.ControlKey] = 0x80;
            try
            {
                Assert(SetKeyboardState(modified), "SetKeyboardState failed");
                SendMessage(f.Canvas.Handle, KeyDown, new IntPtr((int)Keys.G), KeyData(Keys.G));
                SendMessage(f.Canvas.Handle, KeyUp, new IntPtr((int)Keys.G), KeyData(Keys.G, up: true));
                Assert(f.ForwardedKeys == 1 && f.Manager.ShortcutPrompt.Length == 0, "modified key was intercepted");
            }
            finally { SetKeyboardState(original); }
        });
        Check(form, "Empty selection and active interactions preserve host G", f =>
        {
            f.Document.Selection.Clear(); Tap(f.Canvas, Keys.G);
            f.Document.Selection.Add(f.Object);
            f.Canvas.ModifiersEnabled = false; Tap(f.Canvas, Keys.G); f.Canvas.ModifiersEnabled = true;
            f.Canvas.IsActiveInteraction = true; Tap(f.Canvas, Keys.G); f.Canvas.IsActiveInteraction = false;
            f.Canvas.IsActiveWidget = true; Tap(f.Canvas, Keys.G); f.Canvas.IsActiveWidget = false;
            f.Canvas.IsActiveObject = true; Tap(f.Canvas, Keys.G); f.Canvas.IsActiveObject = false;
            Assert(f.ForwardedKeys == 5 && f.Manager.ShortcutPrompt.Length == 0, "host interaction G was intercepted");
        });
        Check(form, "Switching documents away and back invalidates the first tap", f =>
        {
            Tap(f.Canvas, Keys.G); f.Canvas.ChangeDocument(new GH_Document()); f.Canvas.ChangeDocument(f.Document);
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a tap survived document changes");
            Tap(f.Canvas, Keys.G); Assert(f.Manager.ShortcutPrompt.Length > 0, "fresh GG failed");
        });
        Check(form, "Mouse wheel invalidates the first tap", f =>
        {
            Tap(f.Canvas, Keys.G); f.Canvas.Wheel(); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "mouse wheel retained first tap");
        });
        Check(form, "Handle recreation resets taps and reattaches hook", f =>
        {
            Tap(f.Canvas, Keys.G); f.Canvas.Recreate(); f.Canvas.Focus(); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0 && f.ForwardedKeys == 0, "recreated HWND was not safely hooked");
            Tap(f.Canvas, Keys.G); Assert(f.Manager.ShortcutPrompt.Length > 0, "recreated hook did not activate");
        });
        Check(form, "Multiple enabled components have a single owner and transfer after disable", f =>
        {
            using var second = new GroupMembershipManager(() => 0);
            second.Configure(null, f.Document, true, 1, false);
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0 && second.ShortcutPrompt.Length == 0, "duplicate ownership");
            f.Manager.Configure(null, f.Document, false, 1, false);
            Tap(f.Canvas, Keys.G); Assert(second.ShortcutPrompt.Length == 0, "disable transferred stale first tap");
            Tap(f.Canvas, Keys.G); Assert(second.ShortcutPrompt.Length > 0 && f.ForwardedKeys == 0, "next owner failed");
        });
        Check(form, "Navigation reservations preserve plain G and menu scanner respects modified bindings", f =>
        {
            GH_Canvas.NavigationPanLeft = Keys.G;
            try { Tap(f.Canvas, Keys.G); }
            finally { GH_Canvas.NavigationPanLeft = Keys.None; }
            using var menu = new MenuStrip();
            menu.Items.Add(new ToolStripMenuItem("Reserved") { ShortcutKeys = Keys.Control | Keys.G }); form.Controls.Add(menu);
            Assert(CanvasShortcutHook.HasReservedShortcut(f.Canvas, Keys.Control | Keys.G)
                && !CanvasShortcutHook.HasReservedShortcut(f.Canvas, Keys.G), "reservation scanner missed exact binding");
            Assert(f.ForwardedKeys == 1 && f.Manager.ShortcutPrompt.Length == 0, "reserved navigation key was stolen");
        });
        Check(form, "Moving focus to an editor disarms the pending group click", f =>
        {
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "GG did not arm");
            using var editor = new TextBox();
            form.Controls.Add(editor);
            Assert(editor.Focus() && f.Canvas.Focus(), "focus transfer failed");
            Assert(f.Manager.ShortcutPrompt.Length == 0, "GG survived an editor session");
        });
        Check(form, "A canvas shortcut claimed by a peer cancels GG without a second key event", f =>
        {
            var observed = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.KeyObserved.v1");
            void Claim(Keys key) => SendMessage(f.Canvas.Handle, observed, new IntPtr((int)key), new IntPtr(0x10000 | KeyDown));
            Tap(f.Canvas, Keys.G); Claim(Keys.D); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a consumed drawing key did not interrupt GG");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "GG failed to arm");
            Claim(Keys.Escape);
            Assert(f.Manager.ShortcutPrompt.Length == 0 && f.Document.UndoServer.UndoCount == 0,
                "a claimed Escape left a pending group click");
        });
#if HOPPERDRAW_INPUT
        foreach (var groupLast in new[] { false, true })
        Check(form, "HopperDraw filter shares Escape and interrupts mixed taps (Group last: " + groupLast + ")", f =>
        {
            if (groupLast) f.Manager.Configure(null, f.Document, false, 1, false);
            using var draw = hopperdraw.CanvasDrawingShortcut.Register(f.Canvas);
            if (groupLast) f.Manager.Configure(null, f.Document, true, 1, false);
            int escapes = 0, taps = 0;
            draw.InterruptGesture = () => taps = 0;
            draw.Command = key =>
            {
                if (key == Keys.D) { taps++; return true; }
                if (key != Keys.Escape) return false;
                escapes++;
                return true;
            };
            void Arm()
            {
                Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
                Assert(f.Manager.ShortcutPrompt.Length > 0, "GG failed to arm");
            }
            Arm();
            Tap(f.Canvas, Keys.Escape);
            Assert(escapes == 1 && f.Manager.ShortcutPrompt.Length == 0 && f.Characters == 0,
                "filtered Escape failed to cancel both plugins exactly once");
            Arm();
            foreach (var up in new[] { false, true })
            {
                var msg = Message.Create(f.Canvas.Handle, up ? KeyUp : KeyDown,
                    new IntPtr((int)Keys.Escape), KeyData(Keys.Escape, up));
                if (f.Canvas.PreProcessControlMessage(ref msg) != PreProcessControlState.MessageProcessed)
                    SendMessage(msg.HWnd, msg.Msg, msg.WParam, msg.LParam);
            }
            Assert(escapes == 2 && f.Manager.ShortcutPrompt.Length == 0, "host preprocessing lost Escape");
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.D); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0 && taps == 0, "G-D-G crossed a shortcut boundary");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "fresh GG failed");
            Tap(f.Canvas, Keys.D); Tap(f.Canvas, Keys.D);
            Assert(taps == 2 && f.Manager.ShortcutPrompt.Length == 0 && f.Document.UndoServer.UndoCount == 0,
                "switching to drawing left a pending group click or broke DD");
            Arm();
            draw.Command = _ => false;
            Tap(f.Canvas, Keys.Escape);
            Assert(f.Manager.ShortcutPrompt.Length == 0 && f.Characters == 0,
                "idle HopperDraw blocked ordinary Escape");
            Arm();
            TestHostEvents.Escape(); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a Rhino-only Escape left GG armed");
            Arm();
            var original = new byte[256];
            Assert(GetKeyboardState(original), "GetKeyboardState failed");
            var modified = (byte[])original.Clone();
            modified[(int)Keys.ShiftKey] = 0x80;
            try
            {
                Assert(SetKeyboardState(modified), "SetKeyboardState failed");
                hopperdraw.CanvasDrawingShortcut.NotifyClaim(f.Canvas, Keys.D1);
                Assert(f.Manager.ShortcutPrompt.Length == 0, "a modified style key left GG armed");
            }
            finally { SetKeyboardState(original); }
            draw.Drawing = () => true;
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "GG armed during a drawing draft");
            draw.Drawing = () => false;
            Arm();
            hopperdraw.CanvasDrawingShortcut.NotifyClaim(f.Canvas, Keys.None);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a tool strip click left GG armed");
        });
#endif
        foreach (var groupOuter in new[] { false, true })
        Check(form, "A draft between clicks blocks GG until drawing stops (Group outer: " + groupOuter + ")", f =>
        {
            if (groupOuter) f.Manager.Configure(null, f.Document, false, 1, false);
            using (var active = new ActiveDrawingWindow(f.Canvas))
            {
                if (groupOuter) f.Manager.Configure(null, f.Document, true, 1, false);
                Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
                Assert(f.Manager.ShortcutPrompt.Length == 0 && f.ForwardedKeys == 2, "GG captured a key during a draft");
            }
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "GG did not recover after drawing");
        });
        Check(form, "G held while a draft ends never counts as a tap", f =>
        {
            using (var active = new ActiveDrawingWindow(f.Canvas))
                SendMessage(f.Canvas.Handle, KeyDown, new IntPtr((int)Keys.G), KeyData(Keys.G));
            SendMessage(f.Canvas.Handle, KeyDown, new IntPtr((int)Keys.G), KeyData(Keys.G, repeat: true));
            SendMessage(f.Canvas.Handle, KeyUp, new IntPtr((int)Keys.G), KeyData(Keys.G, up: true));
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "the held key supplied the first tap");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "fresh GG failed after the draft");
        });
        Check(form, "A draft that starts between two taps discards the first", f =>
        {
            Tap(f.Canvas, Keys.G);
            using (var active = new ActiveDrawingWindow(f.Canvas)) Tap(f.Canvas, Keys.G);
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a tap survived the draft");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "fresh GG failed after the draft");
        });
        Check(form, "Host-only Escape disarms GG and interrupts partial gestures", f =>
        {
            Tap(f.Canvas, Keys.G); TestHostEvents.Escape(); Application.DoEvents(); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length == 0, "a partial GG survived host Escape");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "GG failed to arm");
            TestHostEvents.Escape(); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Length == 0, "host Escape left a destination armed");
        });
        Check(form, "A pending destination gets Escape before the host dialog", f =>
        {
            using var button = new Button();
            form.Controls.Add(button);
            var clicks = 0;
            button.Click += (_, _) => clicks++;
            form.CancelButton = button;
            try
            {
                Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
                Tap(f.Canvas, Keys.Escape);
                Assert(f.Manager.ShortcutPrompt.Length == 0 && clicks == 0, "dialog intercepted pending Escape");
                Tap(f.Canvas, Keys.Escape);
                Assert(clicks == 1, "GG intercepted idle Escape");
            }
            finally { form.CancelButton = null; }
        });
        Check(form, "Canvas Escape cancels GG and consumes its translated character", f =>
        {
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.Escape);
            Assert(f.Manager.ShortcutPrompt.Length == 0 && f.ForwardedKeys == 0 && f.Characters == 0,
                "Escape failed to cancel or escaped to the editor");
        });
        foreach (var groupLast in new[] { false, true })
        foreach (var host in new[] { "none", "before", "after" })
        Check(form, $"Escape has one owner (Group last: {groupLast}, host: {host})", f =>
        {
            if (groupLast) f.Manager.Configure(null, f.Document, false, 1, false);
            var cancelled = false;
            KeyEventHandler peerEscape = (_, e) =>
            {
                if (e.KeyCode != Keys.Escape || e.Handled || cancelled) return;
                cancelled = true; e.Handled = true; e.SuppressKeyPress = true;
            };
            KeyEventHandler hostAfter = (_, e) =>
            {
                if (host == "after" && e.KeyCode == Keys.Escape) TestHostEvents.Escape();
            };
            f.Canvas.KeyDown += peerEscape;
            try
            {
                if (groupLast) f.Manager.Configure(null, f.Document, true, 1, false);
                Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
                f.Canvas.KeyDown += hostAfter;
                QueueTap(f.Canvas, Keys.Escape);
                if (host == "before") TestHostEvents.Escape();
                Application.DoEvents();
                Assert(cancelled == groupLast && (f.Manager.ShortcutPrompt.Length > 0) == groupLast && f.Characters == 0,
                    "Escape cancelled two operations or the wrong owner");
                Tap(f.Canvas, Keys.Escape);
                Assert(cancelled && f.Manager.ShortcutPrompt.Length == 0, "second Escape failed to cancel the remaining operation");
            }
            finally { f.Canvas.KeyDown -= peerEscape; f.Canvas.KeyDown -= hostAfter; }
        });
        Check(form, "Preprocessed native menu commands interrupt GG through their key release", f =>
        {
            var clicks = 0;
            using var menu = new MenuStrip();
            menu.Items.Add(new ToolStripMenuItem("Command", null, (_, _) => clicks++) { ShortcutKeys = Keys.F5 });
            form.Controls.Add(menu); form.MainMenuStrip = menu; f.Canvas.Focus();
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.F5); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(clicks == 1 && f.Manager.ShortcutPrompt.Length == 0, "native menu preprocessing hid the interruption");
            form.MainMenuStrip = null;
        });
        Check(form, "Preprocessed native menu press interrupts GG before its key release", f =>
        {
            var clicks = 0;
            using var menu = new MenuStrip();
            menu.Items.Add(new ToolStripMenuItem("Command", null, (_, _) => clicks++) { ShortcutKeys = Keys.F5 });
            form.Controls.Add(menu); form.MainMenuStrip = menu; f.Canvas.Focus();
            QueueTap(f.Canvas, Keys.G);
            Assert(PostMessage(f.Canvas.Handle, KeyDown, new IntPtr((int)Keys.F5), KeyData(Keys.F5)), "F5 down post failed");
            QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(clicks == 1 && f.Manager.ShortcutPrompt.Length == 0, "preprocessed held F5 did not reset the first G tap");
            Assert(PostMessage(f.Canvas.Handle, KeyUp, new IntPtr((int)Keys.F5), KeyData(Keys.F5, up: true)), "F5 up post failed");
            Application.DoEvents(); form.MainMenuStrip = null;
        });
        foreach (var groupOuter in new[] { false, true })
        Check(form, "Peer plugin preserves mixed-key interruptions (Group outer: " + groupOuter + ")", f =>
        {
            if (groupOuter) f.Manager.Configure(null, f.Document, false, 1, false);
            using var peer = new PeerDrawingHook(f.Canvas);
            if (groupOuter) f.Manager.Configure(null, f.Document, true, 1, false);
            QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.D); QueueTap(f.Canvas, Keys.G); Application.DoEvents();
            Assert(f.Manager.ShortcutPrompt.Length == 0, "G-D-G activated GG through peer hook");
            QueueTap(f.Canvas, Keys.D); QueueTap(f.Canvas, Keys.G); QueueTap(f.Canvas, Keys.D); Application.DoEvents();
            Assert(peer.Activations == 0, "D-G-D activated peer through Group hook");
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "GG stopped working with peer hook installed");
            Tap(f.Canvas, Keys.D); Tap(f.Canvas, Keys.D);
            Assert(peer.Activations == 1 && f.ForwardedKeys == 0 && f.Characters == 0,
                "peer DD stopped working or captured keys/characters escaped");
            // Detaching an inner NativeWindow must not break the outer subclass.
            if (groupOuter)
            {
                peer.Dispose(); f.Manager.Configure(null, f.Document, false, 1, false);
                f.Manager.Configure(null, f.Document, true, 1, false);
                Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
                Assert(f.Manager.ShortcutPrompt.Length > 0, "inner peer disposal broke Group hook");
            }
            else
            {
                f.Manager.Configure(null, f.Document, false, 1, false);
                Tap(f.Canvas, Keys.D); Tap(f.Canvas, Keys.D);
                Assert(peer.Activations == 2, "inner Group disposal broke peer hook");
            }
        });
        Check(form, "Layout-dependent G characters are consumed by physical scan code", f =>
        {
            SendMessage(f.Canvas.Handle, KeyDown, new IntPtr((int)Keys.G), KeyData(Keys.G));
            SendMessage(f.Canvas.Handle, KeyUp, new IntPtr((int)Keys.G), KeyData(Keys.G, up: true));
            SendMessage(f.Canvas.Handle, Character, new IntPtr('\u0443'), KeyData(Keys.G));
            Assert(f.ForwardedKeys == 0 && f.Characters == 0, "non-Latin mapped character escaped");
        });
        Check(form, "Disposal removes hook and restores original editor routing", f =>
        {
            f.Manager.Dispose(); Tap(f.Canvas, Keys.G);
            Assert(f.ForwardedKeys == 1 && f.Characters == 1, "disposed hook kept consuming G");
        });
        Check(form, "Document sessions transfer native shortcuts and unload removes the HWND registration", f =>
        {
            f.Manager.Dispose();
            var first = new HopperGroupComponent();
            var second = new HopperGroupComponent();
            f.Document.Add(first); f.Document.Add(second);
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(first.Manager.ShortcutPrompt.Length > 0 && second.Manager.ShortcutPrompt.Length == 0
                && f.Document.HandlerCount == 3, "sessions duplicated native shortcut work");
            first.Locked = true;
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(second.Manager.ShortcutPrompt.Length > 0 && first.Manager.ShortcutPrompt.Length == 0,
                "native shortcut did not transfer to the successor");
            second.DocumentContextChanged(f.Document, GH_DocumentContext.Unloaded);
            Assert(f.Document.HandlerCount == 0, "unload retained document handlers");
            var forwarded = f.ForwardedKeys;
            Tap(f.Canvas, Keys.G);
            Assert(f.ForwardedKeys == forwarded + 1, "unload kept the HWND shortcut registered");
            first.Locked = false;
            first.DocumentContextChanged(f.Document, GH_DocumentContext.Loaded);
            second.DocumentContextChanged(f.Document, GH_DocumentContext.Loaded);
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(first.Manager.ShortcutPrompt.Length > 0 && second.Manager.ShortcutPrompt.Length == 0
                && f.Document.HandlerCount == 3, "reload failed to reattach one native owner");
            first.DocumentContextChanged(f.Document, GH_DocumentContext.Close);
        });
        Check(form, "Native eligibility exceptions are contained and GG can recover", f =>
        {
            f.Document.SelectionError = new InvalidOperationException("Injected native shortcut eligibility failure");
            Tap(f.Canvas, Keys.G);
            Assert(f.Manager.DebugLog.Contains("CanCaptureShortcut"), "native eligibility callback escaped its guard");
            f.Document.SelectionError = null;
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(f.Manager.ShortcutPrompt.Length > 0, "native shortcut did not recover");
        });
        Check(form, "Native dispatch exceptions reset the physical tap and allow fresh GG", f =>
        {
            f.Manager.Dispose();
            var fail = true;
            using var manager = new GroupMembershipManager(() => fail
                ? throw new InvalidOperationException("Injected native shortcut dispatch failure")
                : System.Diagnostics.Stopwatch.GetTimestamp());
            manager.Configure(null, f.Document, true, 1, false);
            Tap(f.Canvas, Keys.G);
            Assert(manager.DebugLog.Contains("DispatchNativeShortcut") && manager.ShortcutPrompt.Length == 0,
                "native dispatch failure escaped or left a pending shortcut");
            fail = false;
            Tap(f.Canvas, Keys.G); Tap(f.Canvas, Keys.G);
            Assert(manager.ShortcutPrompt.Length > 0, "dispatch failure prevented fresh native taps");
        });
    }

    private sealed class IconProbe : HopperGroupComponent
    {
        internal Bitmap ComponentIcon => Icon;
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly GH_Document Document = new GH_Document();
        internal readonly Obj Object = new Obj();
        internal readonly GH_Canvas Canvas;
        internal readonly GroupMembershipManager Manager;
        internal long Timestamp;
        internal int TapWindow = SystemInformation.DoubleClickTime;
        internal int ForwardedKeys, Characters;
        private readonly Form _form;
        private readonly KeyEventHandler _keyHandler;
        private readonly KeyPressEventHandler _characterHandler;

        internal Fixture(Form form)
        {
            Manager = new GroupMembershipManager(() => Timestamp, () => TapWindow);
            _form = form;
            Canvas = new GH_Canvas { Document = Document, Location = new Point(5, 30), Size = new Size(300, 200) };
            Document.Add(Object); Document.Selection.Add(Object); Instances.ActiveCanvas = Canvas;
            form.Controls.Add(Canvas); form.Activate(); Assert(Canvas.Focus(), "canvas focus failed");
            _keyHandler = (_, e) =>
            {
                if (Canvas.Focused && e.KeyCode >= Keys.A && e.KeyCode <= Keys.Z)
                { ForwardedKeys++; e.Handled = true; }
            };
            _characterHandler = (_, e) => { if (Canvas.Focused) { Characters++; e.Handled = true; } };
            form.KeyDown += _keyHandler; form.KeyPress += _characterHandler;
            Manager.Configure(null, Document, true, 1, false);
        }

        public void Dispose()
        {
            Manager.Dispose(); Canvas.Dispose(); Instances.ActiveCanvas = null;
            _form.KeyDown -= _keyHandler; _form.KeyPress -= _characterHandler;
        }
    }

    private sealed class ActiveDrawingWindow : NativeWindow, IDisposable
    {
        private readonly int _query = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1");
        internal ActiveDrawingWindow(Control canvas) => AssignHandle(canvas.Handle);
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == _query) message.Result = new IntPtr(1);
            else base.WndProc(ref message);
        }
        public void Dispose() => ReleaseHandle();
    }

    // Independent plugin stand-in using the shared observation protocol, with
    // its own NativeWindow in either subclass order. No Draw project dependency.
    private sealed class PeerDrawingHook : NativeWindow, IDisposable
    {
        private readonly int _observed = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.KeyObserved.v1");
        private int _taps, _characters;
        internal int Activations;
        internal PeerDrawingHook(Control canvas) => AssignHandle(canvas.Handle);
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == _observed)
            {
                if ((Keys)message.WParam.ToInt32() != Keys.D) _taps = 0;
                base.WndProc(ref message); return;
            }
            if (message.Msg == KeyDown)
            {
                SendMessage(Handle, _observed, message.WParam, new IntPtr(message.Msg));
                if ((Keys)message.WParam.ToInt32() == Keys.D)
                {
                    _characters++;
                    if (++_taps == 2) { _taps = 0; Activations++; }
                    return;
                }
            }
            else if (message.Msg == KeyUp && (Keys)message.WParam.ToInt32() == Keys.D) return;
            else if (message.Msg == Character && _characters > 0
                && ((message.LParam.ToInt64() >> 16) & 0xff) == MapVirtualKey((uint)Keys.D, 0))
            {
                _characters--; return;
            }
            base.WndProc(ref message);
        }
        public void Dispose() { if (Handle != IntPtr.Zero) ReleaseHandle(); }
    }
}
