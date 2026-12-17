using System;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;

internal static partial class PolicyTests
{
    private static void RunPendingTransfers(Action<string, Action> check)
    {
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

        check("Undo restores an accepted outside placement without swallowing an unplaced paste", () =>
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
            Assert(!Holds(group, outside) && Holds(group, pasted) && f.Manager.LastChangeCount == 1,
                "Undo lost an accepted placement or suppressed an unrelated paste");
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
