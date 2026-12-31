using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Undo;
using Grasshopper.Kernel.Undo.Actions;
using HopperGroup;

namespace HopperFormat
{
    internal sealed class FormatUndoRecord : GH_UndoRecord
    {
        public Guid[] HopperLayoutObjectIds { get; set; }
    }
}

// Contracts with the other Hopper plugins and with files saved by older versions.
internal static partial class PolicyTests
{
    // HopperFormat captures every old pivot, applies the layout, then records once.
    // The label is display text: no test may depend on it.
    private static void Format(Fixture f, string label, params (Obj obj, float dx)[] moves) =>
        Format(f, label, true, moves);

    private static void Format(Fixture f, string label, bool scoped, params (Obj obj, float dx)[] moves)
    {
        var actions = moves.Select(move => (IGH_UndoAction)new GH_PivotAction(move.obj)).ToArray();
        foreach (var (obj, dx) in moves) obj.Move(dx);
        if (!scoped)
        {
            f.Document.Record(label, actions);
            return;
        }
        f.Document.RecordLayout(new HopperFormat.FormatUndoRecord
        {
            Name = label, HopperLayoutObjectIds = moves.Select(move => move.obj.InstanceGuid).ToArray()
        }, actions);
    }

    // An unrelated drag and Refresh both reconcile moves made outside the canvas.
    private static void Reconcile(Fixture f, Obj other, bool refresh)
    {
        if (refresh) f.Manager.RefreshAllObjects(); else f.Drag(other, 10);
    }

    private static void RunCompatibility(Action<string, Action> check)
    {
        foreach (var kind in new[] { "none", "scoped", "unscoped" })
        foreach (var refresh in new[] { false, true })
        check($"New object positioned after insertion stays independent (format: {kind}, Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(200));
            var formatted = new Obj(3000); var other = new Obj(4000);
            f.Document.Add(formatted); f.Document.Add(other);
            f.Start();
            var added = new Obj(1000);
            f.Document.Add(added);
            added.Move(-900); // final pivot set after ObjectsAdded, inside the group outline
            if (kind == "scoped") Format(f, "layout", (formatted, 50));
            if (kind == "unscoped") Format(f, "layout", false, (formatted, 50));
            Reconcile(f, other, refresh);
            Assert(!Holds(group, added), "an unrelated layout made a new object join a group");
        });

        foreach (var kind in new[] { "none", "scoped", "unscoped" })
        foreach (var refresh in new[] { false, true })
        check($"Pasted group keeps its members (format: {kind}, Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var formatted = new Obj(3000); var other = new Obj(4000);
            f.Document.Add(formatted); f.Document.Add(other);
            f.Start();
            var a = new Obj(0); var b = new Obj(20);
            var group = new GH_Group(f.Document);
            group.AddObject(a.InstanceGuid); group.AddObject(b.InstanceGuid);
            f.Document.AddBatch(a, b, group);
            a.Move(1500); b.Move(1500); // paste offset applied after ObjectsAdded
            if (kind == "scoped") Format(f, "layout", (formatted, 50));
            if (kind == "unscoped") Format(f, "layout", false, (formatted, 50));
            Reconcile(f, other, refresh);
            Assert(Holds(group, a) && Holds(group, b), "a pasted group lost members");
        });

        check("Opening a file tracks members read after HopperGroup before the first drag", () =>
        {
            using var f = new Fixture();
            var owner = new HopperGroupComponent();
            f.Document.Add(owner);
            // GH_Document.Read inserts later objects without raising ObjectsAdded.
            var anchor = new Obj(0); var member = new Obj(20); var other = new Obj(800);
            var group = new GH_Group(f.Document);
            group.AddObject(anchor.InstanceGuid);
            group.AddObject(member.InstanceGuid);
            f.Document.Objects.AddRange(new IGH_DocumentObject[] { anchor, member, other, group });
            owner.DocumentContextChanged(f.Document, GH_DocumentContext.Open);
            owner.DocumentContextChanged(f.Document, GH_DocumentContext.Loaded);
            Assert(!f.Document.IsModified && f.Document.UndoServer.UndoCount == 0, "opening a file created an edit");
            f.Document.Record("Script", new GH_PivotAction(member));
            member.Move(-800);
            Format(f, "layout", (other, 400));
            owner.Manager.RefreshAllObjects();
            Assert(!Holds(group, member), "the first external move after opening was lost");
            f.Document.Delete(owner);
        });
        check("Membership Undo and Redo after saving dirty only Group's own records", () =>
        {
            using var f = new Fixture();
            var moved = new Obj(20);
            var group = f.Group(new Obj(0), moved);
            f.Start();
            f.Drag(moved, 800);
            Assert(!Holds(group, moved), "member failed to exit");
            var action = f.Document.UndoUtil.LastAction;
            f.Document.IsModified = false;
            action.Undo(f.Document);
            Assert(Holds(group, moved) && f.Document.IsModified, "Undo after save left restored membership clean");
            f.Document.IsModified = false;
            action.Redo(f.Document);
            Assert(!Holds(group, moved) && f.Document.IsModified, "Redo after save left removed membership clean");
            f.Document.IsModified = false;
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            Assert(!f.Document.IsModified, "unrelated native Undo dirtied the document");
        });
        foreach (var refresh in new[] { false, true })
        foreach (var sameGroup in new[] { false, true })
        check($"Scoped Format keeps unrelated exits pending (Refresh: {refresh}, same group: {sameGroup})", () =>
        {
            using var f = new Fixture();
            var moved = new Obj(20); var formatted = new Obj(40); var other = new Obj(3000);
            var group = sameGroup ? f.Group(new Obj(0), moved, formatted) : f.Group(new Obj(0), moved);
            var target = sameGroup ? group : f.Group(new Obj(80), formatted);
            f.Document.Add(other);
            f.Start();
            f.Document.Record("Script", new GH_PivotAction(moved));
            moved.Move(-800);
            Format(f, "layout", (formatted, 400));
            Assert(Holds(group, moved), "Format prematurely changed unrelated membership");
            Reconcile(f, other, refresh);
            Assert(!Holds(group, moved) && Holds(target, formatted), "Format swallowed a pending exit or lost a formatted member");
        });
        foreach (var label in new[] { "Format selection", "Renamed in a later version", "整列", "Drag", null })
        foreach (var refresh in new[] { false, true })
        check($"A recorded layout keeps members it moved past the old exit boundary (label: {label ?? "none"}, Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var b = new Obj(20); var c = new Obj(40); var other = new Obj(3000);
            var group = f.Group(a, b, c);
            f.Document.Add(other);
            f.Start();
            Format(f, label, (b, 300), (c, 600));
            Reconcile(f, other, refresh);
            Assert(Holds(group, a) && Holds(group, b) && Holds(group, c) && f.Manager.LastChangeCount == 0
                && f.Document.UndoServer.UndoCount == 1, "formatting changed group membership");
        });
        foreach (var refresh in new[] { false, true })
        check($"A recorded layout cannot enrol members in a neighbour's old outline (Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var b = new Obj(20); var c = new Obj(400); var d = new Obj(500); var other = new Obj(3000);
            var first = f.Group(a, b); var second = f.Group(c, d);
            f.Document.Add(other);
            f.Start();
            // The first group spreads over the area the second one has just left.
            Format(f, "layout", (b, 430), (c, 400), (d, 500));
            Reconcile(f, other, refresh);
            Assert(Holds(first, a) && Holds(first, b) && !Holds(second, b) && Holds(second, c) && Holds(second, d),
                "formatting moved a member into the neighbouring group");
        });
        foreach (var kind in new[] { "pivots", "layouts", "both" })
        check($"Pivot and panel layout records are both recognized ({kind})", () =>
        {
            using var f = new Fixture();
            var b = new Obj(20); var c = new Obj(40);
            var group = f.Group(new Obj(0), b, c);
            f.Start();
            var record = new IGH_UndoAction[]
            {
                kind == "layouts" ? new GH_LayoutAction(b) : new GH_PivotAction(b),
                kind == "pivots" ? new GH_PivotAction(c) : new GH_LayoutAction(c)
            };
            b.Move(300); c.Move(600);
            f.Document.Record("layout", record);
            f.Manager.RefreshAllObjects();
            Assert(Holds(group, b) && Holds(group, c), "a layout record was not recognized");
        });
        check("Shift held while choosing a menu command does not hide a recorded layout", () =>
        {
            using var f = new Fixture();
            var b = new Obj(20);
            var group = f.Group(new Obj(0), b);
            f.Start();
            Control.ModifierKeys = Keys.Shift;
            try { Format(f, "layout", (b, 300)); }
            finally { Control.ModifierKeys = Keys.None; }
            f.Manager.RefreshAllObjects();
            Assert(Holds(group, b), "a modifier other than Alt rejected the layout");
        });
        check("A moved member stays in its parent when formatted over an edited child", () =>
        {
            using var f = new Fixture();
            var moved = new Obj(-200); var added = new Obj(200);
            var child = f.Group(new Obj(100));
            var parent = f.Group(child, moved, new Obj(500));
            f.Document.Add(added);
            f.Start();
            child.AddObject(added.InstanceGuid);
            Format(f, "layout", (moved, 350));
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, moved) && !Holds(child, moved), "Refresh reparented a formatted member");
        });
        check("A loose object formatted over a group stays independent on Refresh", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(200));
            var loose = new Obj(1000);
            f.Document.Add(loose);
            f.Start();
            Format(f, "layout", (loose, -900));
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, loose), "Refresh grouped a formatted loose object");
        });
        check("A recorded layout keeps an earlier edit to an empty child", () =>
        {
            using var f = new Fixture();
            var stationary = new Obj(150); var first = new Obj(100); var second = new Obj(200); var other = new Obj(3000);
            var child = f.Group();
            var parent = f.Group(child, stationary, new Obj(-200), new Obj(500));
            f.Document.AddBatch(first, second, other);
            f.Start();
            child.AddObject(first.InstanceGuid); child.AddObject(second.InstanceGuid);
            Format(f, "layout", (other, 100));
            f.Manager.RefreshAllObjects();
            Assert(Holds(child, stationary) && !Holds(parent, stationary), "the first members of an empty child were forgotten");
        });
        check("A recorded layout keeps an earlier removal of a group's last member", () =>
        {
            using var f = new Fixture();
            var removed = new Obj(100); var formatted = new Obj(-200);
            var child = f.Group(removed);
            var outer = f.Group(formatted, new Obj(500));
            f.Start();
            child.RemoveObject(removed.InstanceGuid);
            Format(f, "layout", (formatted, 20));
            f.Manager.RefreshAllObjects();
            Assert(!Holds(child, removed) && !Holds(outer, removed), "Refresh regrouped a manually removed member");
        });
        check("A panel resized in place becomes part of the exit boundary", () =>
        {
            using var f = new Fixture();
            var panel = new Obj(20);
            var group = f.Group(new Obj(0), panel);
            f.Start();
            var action = new GH_LayoutAction(panel);
            panel.Attributes.Bounds = new System.Drawing.RectangleF(20, 0, 600, 10);
            f.Document.Record("layout", action);
            f.Document.Selection.Add(panel);
            f.Drag(panel, 5);
            Assert(Holds(group, panel), "a small drag ejected a panel that formatting had widened");
        });
        check("A pasted group can be formatted before its first drag", () =>
        {
            using var f = new Fixture();
            f.Start();
            var a = new Obj(0); var b = new Obj(20);
            var group = new GH_Group(f.Document);
            group.AddObject(a.InstanceGuid); group.AddObject(b.InstanceGuid);
            f.Document.AddBatch(a, b, group);
            Format(f, "layout", (b, 300));
            f.Document.Selection.Add(b);
            f.Drag(b, 20);
            Assert(Holds(group, a) && Holds(group, b), "a small drag ejected a formatted new member");
        });
        foreach (var distance in new[] { 20f, 1000f })
        check($"A native drag recorded before mouse-up still places its object (distance: {distance})", () =>
        {
            using var f = new Fixture();
            var b = new Obj(20);
            var group = f.Group(new Obj(0), b);
            f.Start();
            f.Document.Selection.Add(b);
            // GH_DragInteraction records while it is still the active interaction.
            f.Canvas.Down();
            f.Canvas.IsActiveInteraction = true;
            var action = new GH_PivotAction(b);
            b.Move(distance);
            f.Document.Record("Drag", action);
            f.Canvas.IsActiveInteraction = false;
            f.Canvas.Up();
            Assert(Holds(group, b) == distance < 100 && f.Document.UndoServer.UndoCount == 1,
                "the drag's own record was taken for a layout command");
        });
        check("A script that records before moving keeps the accumulated exit boundary", () =>
        {
            using var f = new Fixture();
            var b = new Obj(10);
            var group = f.Group(new Obj(0), b);
            f.Start();
            f.Document.Selection.Add(b);
            f.Drag(b, 30);
            Assert(Holds(group, b), "the setup drag left the group");
            f.Document.Record("Move", new GH_PivotAction(b));
            b.Move(30);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, b), "a record without a layout change moved the exit boundary");
        });
        check("A script that records before moving a new object keeps it independent", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(200));
            f.Start();
            var added = new Obj(1000);
            f.Document.Add(added);
            f.Document.Record("Move", new GH_PivotAction(added));
            added.Move(-900);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, added), "a record without a layout change ended the insertion");
        });
        foreach (var member in new[] { false, true })
        check($"An object first measured during formatting stays where it was put (member: {member})", () =>
        {
            using var f = new Fixture();
            var late = new Obj(-200); var added = new Obj(200); var other = new Obj(3000);
            late.Attributes.Bounds = default;
            var child = f.Group(new Obj(100));
            var parent = f.Group(child, new Obj(-300), new Obj(500));
            f.Document.AddBatch(late, added, other);
            if (member) parent.AddObject(late.InstanceGuid);
            f.Start();
            late.Attributes.Bounds = new System.Drawing.RectangleF(-200, 0, 10, 10);
            child.AddObject(added.InstanceGuid);
            Format(f, "layout", (late, 350), (other, 10));
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, late) == member && !Holds(child, late), "Refresh regrouped a formatted object");
        });
        foreach (var member in new[] { false, true })
        check($"A panel resized in place over an edited group stays where it was (member: {member})", () =>
        {
            using var f = new Fixture();
            var panel = new Obj(20); var added = new Obj(350);
            var child = f.Group(new Obj(100));
            var parent = f.Group(child, new Obj(500));
            f.Document.AddBatch(panel, added);
            if (member) parent.AddObject(panel.InstanceGuid);
            f.Start();
            child.AddObject(added.InstanceGuid);
            var action = new GH_LayoutAction(panel);
            panel.Attributes.Bounds = new System.Drawing.RectangleF(20, 0, 400, 10);
            f.Document.Record("layout", action);
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, panel) == member && !Holds(child, panel), "Refresh regrouped a resized panel");
        });
        check("A recorded layout does not treat an untouched empty group as edited", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var other = new Obj(3000); var loose = new Obj(0);
            var group = f.Group(a);
            f.Document.Add(other);
            f.Start();
            f.Document.Add(loose);
            group.RemoveObject(a.InstanceGuid);
            f.Drag(other, 10);
            Format(f, "layout", (other, 10));
            f.Document.UndoServer.UndoRecords[0].Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            group.AddObject(a.InstanceGuid);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            f.Manager.RefreshAllObjects();
            Assert(Holds(group, a) && !Holds(group, loose), "Refresh grouped an independent object after Undo");
        });
        check("A first measurement does not make an early record look like a layout", () =>
        {
            using var f = new Fixture();
            var b = new Obj(10); var late = new Obj(1000);
            var group = f.Group(new Obj(0), b);
            f.Start();
            f.Document.Selection.Add(b);
            f.Drag(b, 30);
            late.Attributes.Bounds = default;
            f.Document.Add(late);
            late.Attributes.Bounds = new System.Drawing.RectangleF(1000, 0, 10, 10);
            f.Document.Record("Move", new GH_PivotAction(late), new GH_PivotAction(b));
            late.Move(-980); b.Move(30);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, late), "the new object lost its independence");
            Assert(!Holds(group, b), "the exit boundary was reset");
        });
        foreach (var gg in new[] { false, true })
        check($"Members placed in an empty parent stay there on Refresh (after GG: {gg})", () =>
        {
            using var f = new Fixture();
            var direct = new Obj(150); var added = new Obj(200); var x = new Obj(3000); var y = new Obj(3100);
            var child = f.Group(new Obj(100));
            var unrelated = f.Group(y);
            f.Document.AddBatch(direct, added, x);
            f.Start();
            child.AddObject(added.InstanceGuid);
            var parent = f.Group();
            if (gg)
            {
                f.Document.Selection.Add(x); f.Document.Selection.Add(unrelated);
                f.Canvas.GG();
                Assert(Holds(unrelated, x), "the unrelated GG did nothing");
            }
            parent.AddObject(child.InstanceGuid); parent.AddObject(direct.InstanceGuid);
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, direct) && !Holds(child, direct), "Refresh overrode the explicit parent");
        });
        foreach (var (change, kind) in new[] { ("resize", "pivot"), ("annotation", "pivot"), ("annotation", "layout"), ("annotation", "both") })
        check($"An unrelated size or annotation change does not make an early record look like a layout ({change}, {kind})", () =>
        {
            using var f = new Fixture();
            var b = new Obj(10); var other = new Obj(3000); var drawn = new Annotation(4000);
            var group = f.Group(new Obj(0), b);
            f.Document.AddBatch(other, drawn);
            f.Start();
            f.Document.Selection.Add(b);
            f.Drag(b, 30);
            f.Document.Selection.Clear();
            if (change == "resize") other.Attributes.Bounds = new System.Drawing.RectangleF(3000, 0, 80, 10);
            else { f.Document.Selection.Add(drawn); f.Drag(drawn, 50); }
            IGH_UndoAction pivot = new GH_PivotAction(b), layout = new GH_LayoutAction(b);
            f.Document.Record("Move", kind == "pivot" ? new[] { pivot } : kind == "layout" ? new[] { layout } : new[] { pivot, layout });
            b.Move(30);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, b), "the exit boundary was reset");
        });
        check("The recorded layout is the exit boundary for the next member drag", () =>
        {
            using var f = new Fixture();
            var b = new Obj(20);
            var group = f.Group(new Obj(0), b, new Obj(40));
            f.Start();
            Format(f, "layout", (b, 300));
            f.Document.Selection.Add(b);
            f.Drag(b, 20);
            Assert(Holds(group, b), "a nudge inside the formatted outline ejected the member");
            f.Drag(b, 1000);
            Assert(!Holds(group, b), "formatting stopped the member leaving by a deliberate drag");
        });
        check("Undoing and redoing a recorded layout keeps membership", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var b = new Obj(20); var other = new Obj(3000);
            var group = f.Group(a, b);
            f.Document.Add(other);
            f.Start();
            Format(f, "layout", (b, 300));
            var record = f.Document.UndoServer.UndoRecords[0];
            record.Undo(f.Document); f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            f.Drag(other, 10);
            Assert(b.Attributes.Pivot.X == 20 && Holds(group, a) && Holds(group, b), "undo changed membership");
            record.Redo(f.Document); f.Document.RaiseUndoStateChanged(GH_UndoOperation.Redo);
            f.Drag(other, 10);
            Assert(b.Attributes.Pivot.X == 320 && Holds(group, a) && Holds(group, b), "redo changed membership");
        });
        check("A recorded layout keeps an earlier manual edit available to Refresh", () =>
        {
            using var f = new Fixture();
            var stationary = new Obj(150); var added = new Obj(200); var formatted = new Obj(-200);
            var child = f.Group(new Obj(100));
            var parent = f.Group(child, stationary, formatted, new Obj(500));
            f.Document.Add(added);
            f.Start();
            child.AddObject(added.InstanceGuid);
            Format(f, "layout", (formatted, 20));
            f.Manager.RefreshAllObjects();
            Assert(Holds(child, stationary) && !Holds(parent, stationary), "formatting discarded the expanded child");
        });

        // Everything else keeps the documented rule: moves made outside a drag are
        // reconciled later. Each case departs from the recorded layout in one way.
        foreach (var state in new[] { "none", "nudge", "press", "interaction", "before", "empty", "mixed" })
        check($"Only an applied layout record settles pending moves ({state})", () =>
        {
            using var f = new Fixture();
            var b = new Obj(20);
            var group = f.Group(new Obj(0), b);
            f.Start();
            IGH_UndoAction pivot = new GH_PivotAction(b);
            // Scripts and the first nudge record before they move anything.
            if (state == "before") f.Document.Record("Format selection", pivot);
            b.Move(1000);
            try
            {
                if (state == "nudge") Control.ModifierKeys = Keys.Alt;
                if (state == "press") Control.MouseButtons = MouseButtons.Left;
                if (state == "interaction") f.Canvas.IsActiveInteraction = true;
                if (state == "nudge" || state == "press" || state == "interaction") f.Document.Record("Format selection", pivot);
                if (state == "empty") f.Document.Record("Format selection");
                if (state == "mixed") f.Document.Record("Format selection", pivot, new GH_GenericObjectAction(group));
            }
            finally { Control.ModifierKeys = Keys.None; Control.MouseButtons = MouseButtons.None; f.Canvas.IsActiveInteraction = false; }
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, b), "an unrelated record accepted a pending move");
        });

        foreach (var joined in new[] { false, true })
        foreach (var refresh in new[] { false, true })
        check($"Formatting around an annotation keeps every membership (joined: {joined}, Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var drawn = new Annotation(60); var a = new Obj(0); var b = new Obj(20); var other = new Obj(3000);
            f.Document.Add(drawn);
            var group = f.Group(a, b);
            if (joined) group.AddObject(drawn.InstanceGuid);
            f.Document.Add(other);
            f.Start();
            // The stationary annotation is outside the old outline and inside the new one.
            Format(f, "layout", (a, -300), (b, 300));
            Reconcile(f, other, refresh);
            Assert(Holds(group, a) && Holds(group, b) && Holds(group, drawn) == joined,
                "formatting near an annotation changed membership");
        });

        check("Definitions saved with 0.2.2 find the same component and parameters", () =>
        {
            // Grasshopper matches a saved component by ID and its parameters by
            // position. These values are copied from the v0.2.2 source.
            var component = new HopperGroupComponent();
            Assert(component.ComponentGuid == new Guid("2D21CCAF-7D8F-4CC7-8B84-679016530E17"), "component ID changed");
            Assert(component.InputSignature().SequenceEqual(new[]
                { "Boolean Enabled=True", "Number Exit Scale=1", "Boolean Refresh=False", "Boolean Debug=False" }), "inputs changed");
            Assert(component.OutputSignature().SequenceEqual(new[]
                { "Text Status", "Integer Groups", "Integer Changes", "Text Log" }), "outputs changed");
        });

        // Opt in to checking the annotation ID against a HopperDraw checkout.
        var draw = Environment.GetEnvironmentVariable("HopperDrawRoot");
        if (!string.IsNullOrEmpty(draw))
            check("HopperDraw still declares the annotation ID", () =>
                Assert(File.ReadAllText(Path.Combine(draw, "Shapes/NativeShapeObject.cs"))
                    .Contains(new Annotation().ComponentGuid.ToString()), "the annotation ID changed"));
    }
}
