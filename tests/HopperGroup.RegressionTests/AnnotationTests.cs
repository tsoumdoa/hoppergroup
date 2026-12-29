using System;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;

internal static partial class PolicyTests
{
    private sealed class Annotation : Obj
    {
        public override Guid ComponentGuid => new("96eaac68-5b6c-45a2-a21d-8d20720b58ed");
        internal Annotation(float x = 0, float y = 0) : base(x, y) { }
    }

    private static void RunAnnotations(Action<string, Action> check)
    {
        // Exercise both HopperDraw insertion and the native Grasshopper Add path.
        foreach (var native in new[] { false, true })
        {
            check($"Drawing an annotation inside a group leaves it ungrouped (native record: {native})", () =>
            {
                using var f = new Fixture();
                var group = f.Group(new Obj(0), new Obj(200));
                f.Start();
                f.Canvas.Down();
                var drawn = new Annotation(100);
                if (native) f.Document.AddWithUndo(drawn); else f.Document.Add(drawn);
                f.Document.Selection.Add(drawn);
                f.Canvas.Up();
                f.Canvas.Down(); f.Canvas.Up();
                f.Manager.RefreshAllObjects();
                Assert(!Holds(group, drawn) && f.Document.UndoServer.UndoCount == (native ? 1 : 0), "the drawing joined the group under it");
            });
        }
        foreach (var external in new[] { false, true })
        {
            foreach (var joined in new[] { false, true })
            {
                check($"Moving an annotation never changes its membership (joined: {joined}, external: {external})", () =>
                {
                    using var f = new Fixture();
                    var drawn = new Annotation(joined ? 100 : 1000);
                    f.Document.Add(drawn);
                    var group = f.Group(new Obj(0), new Obj(200));
                    if (joined) group.AddObject(drawn.InstanceGuid);
                    f.Start();
                    f.Document.Selection.Add(drawn);
                    var dx = joined ? 2000 : -900;
                    if (external) { drawn.Move(dx); f.Manager.RefreshAllObjects(); }
                    else f.Drag(drawn, dx);
                    Assert(Holds(group, drawn) == joined, "a move changed the annotation's group");
                });
            }
        }
        check("Drawing and dragging an annotation leave pending component moves alone", () =>
        {
            using var f = new Fixture();
            var part = new Obj(0);
            var group = f.Group(part, new Obj(100));
            f.Start();
            part.Move(1000);
            var drawn = new Annotation(30);
            f.Canvas.Down();
            f.Document.Add(drawn);
            f.Document.Selection.Add(drawn);
            f.Canvas.Up();
            f.Drag(drawn, 10);
            Assert(Holds(group, part) && !Holds(group, drawn) && f.Document.UndoServer.UndoCount == 0,
                "an annotation gesture committed unrelated changes");
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, part), "the drawing gesture lost a pending component move");
        });
        check("A dragged annotation extends the outline for the next component drag", () =>
        {
            using var f = new Fixture();
            var part = new Obj(0);
            var drawn = new Annotation(60);
            var group = f.Group(part, new Obj(30), drawn);
            f.Start();
            f.Drag(drawn, 150);
            f.Drag(part, 120);
            Assert(Holds(group, part) && Holds(group, drawn) && f.Document.UndoServer.UndoCount == 0,
                "the next drag ignored the annotation's new position");
        });
        foreach (var refresh in new[] { false, true })
        foreach (var inside in new[] { false, true })
        check($"External movement uses the updated annotation outline (Refresh: {refresh}, member: {inside})", () =>
        {
            using var f = new Fixture();
            var part = new Obj(inside ? 0 : 1000);
            var drawn = new Annotation(60);
            var group = f.Group(new Obj(30), drawn);
            var other = new Obj(2000);
            f.Document.AddBatch(part, other);
            if (inside) group.AddObject(part.InstanceGuid);
            f.Start();
            f.Drag(drawn, 200);
            part.Move(inside ? 160 : -840);
            if (refresh) f.Manager.RefreshAllObjects(); else f.Drag(other, 10);
            Assert(Holds(group, part) && Holds(group, drawn), "external movement ignored the new annotation position");
        });

        check("GG still adds an annotation", () =>
        {
            using var f = new Fixture();
            var drawn = new Annotation(1000); f.Document.Add(drawn);
            var group = f.Group(new Obj(0), new Obj(200));
            f.Start();
            f.Document.Selection.Add(drawn); f.Document.Selection.Add(group);
            f.Canvas.GG();
            Assert(Holds(group, drawn), "GG did not add the annotation");
        });
        foreach (var only in new[] { false, true })
        {
            check($"A group holding an annotation still transfers whole (annotation only: {only})", () =>
            {
                using var f = new Fixture();
                var drawn = new Annotation(0); var part = only ? new Annotation(30) : new Obj(30);
                var child = f.Group(drawn, part);
                var target = f.Group(new Obj(400, -100), new Obj(700, 100));
                f.Start();
                f.Document.Selection.Add(child);
                f.Canvas.Down(); drawn.Move(500); part.Move(500); f.Canvas.Up();
                Assert(Holds(target, child) && Holds(child, drawn) && Holds(child, part) && !Holds(target, drawn),
                    "the group did not transfer with its contents");
            });
        }
        check("The last component can leave a group that still shows an annotation", () =>
        {
            using var f = new Fixture();
            var part = new Obj(0); var drawn = new Annotation(30);
            var group = f.Group(part, drawn);
            f.Start();
            f.Document.Selection.Add(part);
            f.Drag(part, 1000);
            Assert(!Holds(group, part) && Holds(group, drawn), "the annotation did not count as the visible member");
        });
        check("Deleting a nested group promotes its annotation", () =>
        {
            using var f = new Fixture();
            var drawn = new Annotation(0);
            var child = f.Group(drawn);
            var parent = f.Group(child, new Obj(60));
            f.Start();
            f.Document.Delete(child);
            Assert(Holds(parent, drawn), "the annotation fell out of the parent group");
        });
    }
}
