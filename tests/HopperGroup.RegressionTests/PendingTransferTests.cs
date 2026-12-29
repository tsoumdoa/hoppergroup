using System;
using System.Drawing;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Undo.Actions;

internal static partial class PolicyTests
{
    private static void RunPendingTransfers(Action<string, Action> check)
    {
        foreach (var refresh in new[] { false, true })
        {
            check($"A paste offset cannot nest an intact copied group (Refresh: {refresh})", () =>
            {
                using var f = new Fixture();
                var target = f.Group(new Obj(0, -100), new Obj(1000, 100));
                var other = new Obj(2000);
                f.Document.Add(other);
                f.Start();
                var a = new Obj(-200); var b = new Obj(-100);
                var copy = new GH_Group(f.Document);
                copy.AddObject(a.InstanceGuid); copy.AddObject(b.InstanceGuid);
                f.Document.AddBatch(a, b, copy);
                a.Move(500); b.Move(500);
                if (refresh) f.Manager.RefreshAllObjects(); else f.Drag(other, 10);
                Assert(!Holds(target, copy) && Holds(copy, a) && Holds(copy, b)
                    && target.ObjectIDs.Count == 2 && f.Document.UndoServer.UndoCount == 0,
                    "a paste offset became a group transfer");
                f.Document.Selection.Add(copy);
                f.Canvas.Down(); a.Move(10); b.Move(10); f.Canvas.Up();
                Assert(Holds(target, copy), "the next intentional group drag failed to nest the copy");
            });

            foreach (var gg in new[] { false, true })
            check($"Manual membership overrides a delayed paste offset over a child (GG: {gg}, Refresh: {refresh})", () =>
            {
                using var f = new Fixture();
                var child = f.Group(new Obj(450), new Obj(550));
                var parent = f.Group(new Obj(0, -100), child, new Obj(1000, 100));
                var other = new Obj(2000);
                f.Document.Add(other);
                f.Start();
                var copy = new Obj(0);
                f.Document.Add(copy); copy.Move(500);
                f.Document.Selection.Add(parent); f.Document.Selection.Add(copy);
                if (gg) f.Canvas.GG(); else parent.AddObject(copy.InstanceGuid);
                Assert(Holds(parent, copy), "manual addition failed");
                f.Document.Selection.Clear();
                if (refresh) f.Manager.RefreshAllObjects(); else f.Drag(other, 10);
                Assert(Holds(parent, copy) && !Holds(child, copy), "the paste offset overrode a manual addition");
            });
        }

        foreach (var refresh in new[] { false, true })
        foreach (var method in new[] { "native", "GG", "Ctrl+G" })
        foreach (var destination in new[] { -150, 100, 450 })
        check($"Mixed group uses final paste positions ({method}, x={destination}, Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var existing = new Obj(700); var incoming = new Obj(3000); var other = new Obj(6000);
            f.Document.AddBatch(existing, incoming, other);
            f.Start();
            var a = new Obj(-200); var b = new Obj(-100);
            GH_Group group;
            if (method == "Ctrl+G")
            {
                f.Document.AddBatch(a, b);
                a.Move(600); b.Move(600);
                group = f.Group(a, b, existing);
            }
            else
            {
                group = new GH_Group(f.Document);
                group.AddObject(a.InstanceGuid); group.AddObject(b.InstanceGuid);
                f.Document.AddBatch(a, b, group);
                a.Move(600); b.Move(600);
                if (method == "native") group.AddObject(existing.InstanceGuid);
                else
                {
                    f.Document.Selection.Add(group); f.Document.Selection.Add(existing);
                    f.Canvas.GG();
                    f.Document.Selection.Clear();
                }
            }
            incoming.Move(destination - 3000);
            if (refresh) f.Manager.RefreshAllObjects(); else f.Drag(other, 10);
            Assert(Holds(group, a) && Holds(group, b) && Holds(group, existing)
                && Holds(group, incoming) == (destination == 450), "mixed group used stale insertion coordinates");
        });

        check("Ctrl+G into a new parent takes precedence over a pending child edit", () =>
        {
            using var f = new Fixture();
            var child = f.Group(new Obj(450), new Obj(550));
            var extra = new Obj(470); var part = new Obj(500);
            f.Document.AddBatch(extra, part);
            f.Start();
            child.AddObject(extra.InstanceGuid);
            var parent = f.Group(child, part);
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, part) && !Holds(child, part), "Refresh overrode Ctrl+G");
        });

        foreach (var position in new[] { -150, 350 })
        check($"Parent-first nested paste uses fresh child bounds at {position}", () =>
        {
            using var f = new Fixture();
            var other = new Obj(2000);
            f.Document.Add(other); f.Start();
            var a = new Obj(-200); var b = new Obj(-100);
            var child = new GH_Group(f.Document) { CacheBounds = true };
            var parent = new GH_Group(f.Document) { CacheBounds = true };
            child.AddObject(a.InstanceGuid); child.AddObject(b.InstanceGuid);
            parent.AddObject(child.InstanceGuid);
            f.Document.AddBatch(parent, child, a, b);
            a.Move(500); b.Move(500);
            other.Move(position - 2000);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(parent, other) && Holds(child, other) == (position == 350),
                "parent retained the pre-offset bounds of a cached child");
        });

        foreach (var mode in new[] { "old", "current", "drag" })
        check($"Pending moves use the final pasted outline ({mode})", () =>
        {
            using var f = new Fixture();
            var other = new Obj(2000);
            f.Document.Add(other);
            f.Start();
            var a = new Obj(-200); var b = new Obj(-100);
            var copy = new GH_Group(f.Document);
            copy.AddObject(a.InstanceGuid); copy.AddObject(b.InstanceGuid);
            f.Document.AddBatch(a, b, copy);
            a.Move(500); b.Move(500);
            other.Move(mode == "old" ? -2150 : mode == "current" ? -1650 : 20);
            if (mode == "drag") f.Drag(a, 5); else f.Manager.RefreshAllObjects();
            Assert(Holds(copy, a) && Holds(copy, b) && Holds(copy, other) == (mode == "current"),
                "a pending move restored the pre-paste outline");
        });

        foreach (var refresh in new[] { false, true })
        check($"Ctrl+G retains settled geometry for existing components (Refresh: {refresh})", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var b = new Obj(100);
            var c = new Obj(3000); var other = new Obj(5000);
            f.Document.AddBatch(a, b, c, other);
            f.Start();
            var group = f.Group(a, b);
            a.Move(1000); c.Move(-2500);
            if (refresh) f.Manager.RefreshAllObjects(); else f.Drag(other, 10);
            Assert(!Holds(group, a) && Holds(group, b) && !Holds(group, c),
                "a moved member stretched a new group around an unrelated object");
        });

        foreach (var method in new[] { "GG", "native", "native after insertion" })
        check($"A parent addition takes precedence over earlier child edits ({method})", () =>
        {
            using var f = new Fixture();
            var child = f.Group(new Obj(450), new Obj(550));
            var parent = f.Group(new Obj(0), child, new Obj(1000));
            var extra = new Obj(470); var part = new Obj(500);
            f.Document.Add(extra); f.Document.Add(part);
            f.Start();
            child.AddObject(extra.InstanceGuid);
            if (method == "native after insertion") f.Document.Add(new Obj(3000));
            if (method == "GG")
            {
                f.Document.Selection.Add(parent); f.Document.Selection.Add(part);
                f.Canvas.GG();
            }
            else parent.AddObject(part.InstanceGuid);
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, part) && !Holds(child, part), "an earlier child edit overrode the manual addition");
        });

        check("GG honors a parent choice when a previously empty child becomes visible", () =>
        {
            using var f = new Fixture();
            var child = f.Group();
            var parent = f.Group(new Obj(0), child, new Obj(1000));
            var anchor = new Obj(500); var part = new Obj(500);
            f.Document.AddBatch(anchor, part);
            f.Start();
            child.AddObject(anchor.InstanceGuid);
            f.Document.Selection.Add(parent); f.Document.Selection.Add(part);
            f.Canvas.GG();
            f.Manager.RefreshAllObjects();
            Assert(Holds(parent, part) && !Holds(child, part), "a newly visible child overrode GG");
        });

        check("Auto-pan can end a drag at the original screen pixel", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(100));
            var part = new Obj(200);
            f.Document.Add(part);
            f.Start();
            f.Canvas.Down();
            f.Canvas.Viewport.Offset = new PointF(150, 0);
            part.Move(-150);
            f.Canvas.ClickUp();
            Assert(Holds(group, part), "auto-pan hid a real drag");
        });
        check("Undoing deletion of a group does not make it a new Refresh destination", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(100));
            f.Start();
            var loose = new Obj(40);
            f.Document.Add(loose);
            var deletion = f.Document.DeleteWithUndo("Delete", group);
            deletion.Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, loose), "Refresh captured a component under the restored group");
        });

        check("Undoing GG discards its pending target edit even after an intervening addition", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(100));
            var extra = new Obj(80);
            f.Document.Add(extra);
            f.Start();
            var loose = new Obj(40);
            f.Document.Add(loose);
            var beforeGG = new GH_GenericObjectAction(group);
            f.Document.Selection.Add(group); f.Document.Selection.Add(extra);
            f.Canvas.GG();
            Assert(Holds(group, extra), "GG did not edit the target");
            var insertion = f.Document.AddWithUndo(new Obj(2000));
            insertion.Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            beforeGG.Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, loose) && !Holds(group, extra), "Refresh replayed an undone edit");
        });

        check("Refresh respects a manual removal and nearby independent components", () =>
        {
            using var f = new Fixture();
            var removed = new Obj(50);
            var group = f.Group(new Obj(0), removed, new Obj(100));
            f.Start();
            var loose = new Obj(40);
            f.Document.Add(loose);
            group.RemoveObject(removed.InstanceGuid);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, removed) && !Holds(group, loose), "Refresh treated removal as an invitation to join");
        });

        check("A pasted group with delayed bounds cannot capture a loose neighbor in its batch", () =>
        {
            using var f = new Fixture();
            f.Start();
            var a = new Obj(0); var b = new Obj(100); var loose = new Obj(50);
            var group = new GH_Group(f.Document);
            group.AddObject(a.InstanceGuid); group.AddObject(b.InstanceGuid);
            var left = a.Attributes.Bounds; var right = b.Attributes.Bounds;
            a.Attributes.Bounds = b.Attributes.Bounds = RectangleF.Empty;
            f.Document.AddBatch(a, b, group, loose);
            a.Attributes.Bounds = left; b.Attributes.Bounds = right;
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, loose) && Holds(group, a) && Holds(group, b),
                "late layout was mistaken for group creation");
        });

        foreach (var edit in new[] { "create", "unlock", "expand" })
        {
            check($"Refresh remembers a group after {edit} and unrelated gestures", () =>
            {
                using var f = new Fixture();
                var outside = new Obj(50);
                var other = new Obj(1500);
                f.Document.Add(other);
                var target = edit == "create" ? null : f.Group(new Obj(0), new Obj(edit == "expand" ? 10 : 100));
                if (edit == "unlock") target.NickName = "[lock]";
                f.Start();
                f.Document.AddWithUndo(outside);
                if (edit == "create") target = f.Group(new Obj(0), new Obj(100));
                if (edit == "unlock") target.NickName = "Inputs";
                if (edit == "expand")
                {
                    var edge = new Obj(100);
                    f.Document.Add(edge);
                    target.AddObject(edge.InstanceGuid);
                }
                f.Drag(other, 100);
                f.Document.AddWithUndo(new Obj(2000));
                Assert(!Holds(target, outside), "another gesture moved a stationary object");
                f.Manager.RefreshAllObjects();
                Assert(Holds(target, outside), "Refresh forgot the pending group edit");
                f.Manager.RefreshAllObjects();
                Assert(f.Manager.LastChangeCount == 0, "Refresh applied the same edit twice");
            });
        }

        foreach (var edit in new[] { "GG", "unlock" })
        {
            check($"Refresh dates {edit} before the next insertion without dropping earlier edits", () =>
            {
                using var f = new Fixture();
                var target = f.Group(new Obj(0), new Obj(100));
                if (edit == "unlock") target.NickName = "[lock]";
                var extra = new Obj(80);
                var other = new Obj(1000);
                f.Document.Add(extra); f.Document.Add(other);
                f.Start();
                var earlier = new Obj(30); var later = new Obj(50);
                f.Document.AddWithUndo(earlier);
                if (edit == "unlock") target.NickName = "Inputs";
                else
                {
                    f.Document.Selection.Add(target); f.Document.Selection.Add(extra);
                    f.Canvas.GG();
                    f.Document.Selection.Clear();
                    Assert(Holds(target, extra), "GG failed to edit the target");
                }
                f.Document.AddWithUndo(later);
                f.Drag(other, 10);
                f.Manager.RefreshAllObjects();
                Assert(Holds(target, earlier) && !Holds(target, later),
                    "Refresh treated an earlier manual edit as a new edit after insertion");
            });
        }

        foreach (var undo in new[] { false, true })
        {
            check($"Refresh distinguishes placements before and after group creation (Undo: {undo})", () =>
            {
                using var f = new Fixture();
                var earlier = new Obj(30); var later = new Obj(100);
                f.Start();
                f.Document.AddWithUndo(earlier);
                var edge = new Obj(60);
                var target = f.Group(new Obj(0), edge);
                f.Document.AddWithUndo(later);
                f.Drag(edge, 50);
                if (undo)
                {
                    var deletion = f.Document.DeleteWithUndo("Delete", earlier, later);
                    deletion.Undo(f.Document);
                    f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
                }
                f.Manager.RefreshAllObjects();
                Assert(Holds(target, earlier) && !Holds(target, later),
                    "Refresh lost the original edit or reconsidered a later outside placement");
            });

            check($"A manual child expansion survives unrelated gestures before Refresh (Undo: {undo})", () =>
            {
                using var f = new Fixture();
                var stationary = new Obj(50); var other = new Obj(1000);
                var child = f.Group(new Obj(0));
                var parent = f.Group(child, stationary);
                f.Document.Add(other);
                f.Start();
                f.Manager.RefreshAllObjects();
                var edge = new Obj(100); f.Document.Add(edge); child.AddObject(edge.InstanceGuid);
                f.Drag(other, 100);
                if (undo)
                {
                    var add = f.Document.AddWithUndo(new Obj(2000));
                    add.Undo(f.Document);
                    f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
                }
                f.Manager.RefreshAllObjects();
                Assert(Holds(parent, child) && !Holds(parent, stationary) && Holds(child, stationary),
                    "a pending manual edit to the child was lost");
            });
        }

        check("Undo preserves both an outside drop and a stationary paste", () =>
        {
            using var f = new Fixture();
            var edge = new Obj(60); var outside = new Obj(100);
            var group = f.Group(new Obj(0), edge);
            f.Start();
            f.Document.AddWithUndo(outside);
            f.Drag(edge, 50);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, outside), "outside placement was lost before deletion");
            var pasted = new Obj(30);
            f.Document.AddBatch(pasted, new Obj(1000));
            var deletion = f.Document.DeleteWithUndo("Delete", outside);
            deletion.Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            deletion.Redo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Redo);
            deletion.Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, outside) && !Holds(group, pasted) && f.Manager.LastChangeCount == 0,
                "Undo reconsidered a stationary object");
        });

        foreach (var nested in new[] { false, true })
        foreach (var refresh in new[] { false, true })
        {
            check($"A translated group supplies the next drag's ancestry (nested: {nested}, Refresh: {refresh})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(60);
                Obj leaving = nested ? f.Group(y) : y;
                var source = f.Group(x, leaving);
                var parent = f.Group(new Obj(400, -100), new Obj(900, 100));
                var unrelated = f.Group(new Obj(725, -40), new Obj(775, 40));
                f.Start();
                x.Move(500); y.Move(500);
                if (refresh) f.Manager.RefreshAllObjects();
                f.Document.Selection.Add(leaving);
                f.Drag(y, 190);
                Assert(Holds(parent, source) && Holds(parent, leaving) && !Holds(source, leaving)
                    && !Holds(unrelated, leaving) && Holds(source, x) && (!nested || Holds((GH_Group)leaving, y)),
                    "the drag ignored the translated group's new parent");
            });

            check($"An inward move shrinks the next drag's exit zone (nested: {nested}, Refresh: {refresh})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(1000);
                Obj leaving = nested ? f.Group(x) : x;
                var source = f.Group(leaving, y);
                var destination = f.Group(new Obj(550, -40), new Obj(650, 40));
                f.Start();
                y.Move(-900);
                if (refresh) f.Manager.RefreshAllObjects();
                f.Document.Selection.Add(leaving);
                f.Drag(x, 600);
                Assert(Holds(source, y) && !Holds(source, leaving) && Holds(destination, leaving)
                    && (!nested || Holds((GH_Group)leaving, x)), "the old outline vetoed a valid transfer");
            });
        }
    }
}
