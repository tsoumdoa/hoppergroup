using System;
using System.Drawing;
using System.Linq;
using Grasshopper;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Undo;
using HopperGroup;

// Cases where nested or small groups (or their members) escaped, missed their
// group, or measured Blob groups differently from Grasshopper.
internal static class EscapeTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static GH_Group AddGroup(GH_Document document, params IGH_DocumentObject[] members)
    {
        var group = new GH_Group(document);
        foreach (var member in members)
        {
            if (!document.Objects.Contains(member)) document.Add(member);
            group.AddObject(member.InstanceGuid);
        }
        document.Add(group);
        return group;
    }
    private static void Drag(GH_Canvas canvas, Obj obj, float distance)
    {
        canvas.Down(); obj.Move(distance); canvas.Up();
    }
    private static Obj Component(float x, float y = 0)
    {
        var component = new Obj(x, y);
        component.Attributes.Bounds = new RectangleF(x, y, 60, 45);
        return component;
    }
    // An empty document on the active canvas; build groups, then call Start.
    private static (GH_Document, GH_Canvas) Empty()
    {
        var d = new GH_Document();
        var c = new GH_Canvas { Document = d };
        Instances.ActiveCanvas = c;
        System.Windows.Forms.Control.MousePosition = System.Windows.Forms.Control.Hidden;
        return (d, c);
    }
    private static GroupMembershipManager Start(GH_Document d, float scale = 1)
    {
        var m = new GroupMembershipManager();
        m.Configure(null, d, true, scale, false);
        return m;
    }
    // Group g holds a (x 0) and b (x 60); other (x 1000) is ungrouped. Manager is running.
    private static (GH_Document, GH_Canvas, GroupMembershipManager, GH_Group, Obj, Obj, Obj) Setup()
    {
        var (d, c) = Empty();
        Obj a = new Obj(0), b = new Obj(60), other = new Obj(1000);
        d.Objects.AddRange(new IGH_DocumentObject[] { a, b, other });
        var g = new GH_Group(d);
        d.Objects.Add(g);
        g.AddObject(a.InstanceGuid);
        g.AddObject(b.InstanceGuid);
        return (d, c, Start(d), g, a, b, other);
    }

    internal static void Run(Action<string, Action> check)
    {
        foreach (var externalNudge in new[] { false, true })
        {
            check($"A previously moved member anchors the next member's exit (external nudge: {externalNudge})", () =>
            {
                var (d, c) = Empty();
                var left = Component(0);
                var right = Component(65);
                var group = AddGroup(d, left, right);
                var unrelated = Component(2000);
                d.Add(unrelated);
                Start(d);

                d.Selection.Add(right);
                Drag(c, right, 60);
                Assert(group.ObjectIDs.Contains(right.InstanceGuid), "first move exceeded the exit zone");

                // A script move elsewhere sends this drag through external reconciliation.
                if (externalNudge) unrelated.Move(5);
                d.Selection.Clear();
                d.Selection.Add(left);
                Drag(c, left, 206);
                Assert(group.ObjectIDs.Contains(left.InstanceGuid),
                    "center x=236 was removed despite the stationary outline and buffer reaching x=285");
            });
        }
        check("Search and ribbon placements stay independent through undo and redo until dragged", () =>
        {
            var (d, c) = Empty();
            var child = AddGroup(d, Component(0), Component(145));
            var parent = AddGroup(d, Component(-75, -55), child, Component(215, 55));
            var manager = Start(d);

            c.Down();
            c.ClickUp();
            var placed = Component(72);
            // Grasshopper lays the object out elsewhere, moves its pivot and only expires the layout.
            var laidOut = placed.Attributes.Bounds;
            placed.Attributes.Bounds = new RectangleF(-5000, -5000, 60, 45);
            placed.Attributes.Layout = () => placed.Attributes.Bounds = laidOut;
            d.UndoServer.UndoNames.Add("Earlier edit");
            var record = d.AddWithUndo(placed);

            placed.Attributes.PerformLayout();
            placed.Attributes.Layout = null;
            d.Selection.Add(placed);
            c.Down(); c.ClickUp();
            manager.RefreshAllObjects();
            Assert(!child.ObjectIDs.Contains(placed.InstanceGuid) && !parent.ObjectIDs.Contains(placed.InstanceGuid),
                "placement, click or Refresh grouped the new component");
            Assert(record.Actions.Count == 1 && d.UndoServer.UndoNames.SequenceEqual(new[] { record.Name, "Earlier edit" }),
                "placement changed native undo history");
            record.Undo(d);
            d.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            Assert(!d.Objects.Contains(placed) && !child.ObjectIDs.Contains(placed.InstanceGuid),
                "undo left the new component behind");
            record.Redo(d);
            d.RaiseUndoStateChanged(GH_UndoOperation.Redo);
            manager.RefreshAllObjects();
            Assert(d.Objects.Contains(placed) && !child.ObjectIDs.Contains(placed.InstanceGuid)
                && !parent.ObjectIDs.Contains(placed.InstanceGuid), "redo grouped the restored component");
            Drag(c, placed, 10);
            Assert(child.ObjectIDs.Contains(placed.InstanceGuid) && !parent.ObjectIDs.Contains(placed.InstanceGuid),
                "the first drag inside the group did not join the innermost group");
        });

        check("A pasted selection only groups the objects dragged to an inside destination", () =>
        {
            var (d, c, m, g, a, b, o) = Setup();
            var inside = new Obj(20);
            var outside = new Obj(30);
            var stationary = new Obj(40);
            d.AddBatch(inside, outside, stationary);
            d.Selection.AddRange(new[] { inside, outside, stationary, o });
            Drag(c, o, 10);
            m.RefreshAllObjects();
            Assert(g.ObjectIDs.Count == 2 && d.UndoServer.UndoCount == 0,
                "an unrelated drag or Refresh grouped a stationary paste");
            Drag(c, outside, 500);
            Assert(g.ObjectIDs.Count == 2 && d.UndoServer.UndoCount == 0,
                "dragging away from an overlap changed membership");
            Drag(c, inside, 10);
            Assert(g.ObjectIDs.Count == 3 && g.ObjectIDs.Contains(inside.InstanceGuid),
                "dragging one pasted object changed the wrong memberships");
        });
        check("Refresh releases a dragged component that a script then moves out", () =>
        {
            var (d, c, m, g, a, b, o) = Setup();
            var placed = new Obj(30);
            d.AddWithUndo(placed);
            Drag(c, placed, 10);
            Assert(g.ObjectIDs.Contains(placed.InstanceGuid), "drag did not join the group");
            placed.Move(800);
            m.RefreshAllObjects();
            Assert(!g.ObjectIDs.Contains(placed.InstanceGuid), "Refresh kept a placed component that left the group");
        });
        check("A script move pending at placement uses updated bounds on Refresh", () =>
        {
            var (d, c, m, g, a, b, o) = Setup();
            // The script moves the pivot and only expires the layout; bounds update on the next layout.
            a.Attributes.Pivot = new PointF(a.Attributes.Pivot.X + 500, a.Attributes.Pivot.Y);
            a.Attributes.Layout = () => a.Attributes.Bounds = new RectangleF(500, 0, 10, 10);
            d.AddWithUndo(Component(3000));
            Assert(g.ObjectIDs.Contains(a.InstanceGuid), "placement reconciled an unrelated move");
            m.RefreshAllObjects();
            Assert(!g.ObjectIDs.Contains(a.InstanceGuid), "Refresh reconciled the moved member at its stale bounds");
        });
        check("A nested group notification keeps native Add independent", () =>
        {
            var (d, c, m, g, a, b, o) = Setup();
            var placed = new Obj(30);
            var nestedAdded = false;
            d.ObjectsAdded += (sender, e) =>
            {
                if (nestedAdded || !e.Objects.Contains(placed)) return;
                nestedAdded = true;
                d.Add(new GH_Group(d));
            };
            var record = d.AddWithUndo(placed);
            Assert(nestedAdded && !g.ObjectIDs.Contains(placed.InstanceGuid) && record.Actions.Count == 1,
                "a re-entrant group addition triggered automatic membership");
        });
        check("An unrelated drag reconciles a script-moved child like Refresh", () =>
        {
            bool Released(bool refresh)
            {
                var (d, c) = Empty();
                var member = new Obj(60);
                var child = AddGroup(d, member);
                var sibling = new Obj(65);
                var parent = AddGroup(d, child, sibling);
                var unrelated = new Obj(3000);
                d.Add(unrelated);
                var m = Start(d);
                d.Selection.Add(sibling);
                Drag(c, sibling, 55);
                d.Selection.Clear();
                member.Move(120);
                if (refresh) m.RefreshAllObjects();
                else { d.Selection.Add(unrelated); Drag(c, unrelated, 5); }
                return !parent.ObjectIDs.Contains(child.InstanceGuid);
            }
            Assert(Released(refresh: false) == Released(refresh: true),
                "an unrelated drag and Refresh disagreed about a script-moved child");
        });
        check("A placement leaves pending external moves for the next drag", () =>
        {
            var (d, c, m, g, a, b, o) = Setup();
            a.Move(500);
            d.AddWithUndo(Component(3000));
            Assert(g.ObjectIDs.Contains(a.InstanceGuid), "placement processed the pending external move");
            d.Selection.Add(o);
            Drag(c, o, 5);
            Assert(!g.ObjectIDs.Contains(a.InstanceGuid), "the placement erased a pending external move");
        });

        check("A nested Blob wins over its smaller Box parent", () =>
        {
            foreach (var action in new[] { "drag", "GG click", "GG hover" })
            {
                var (d, c) = Empty();
                var panel = new Obj();
                panel.Attributes.Bounds = new RectangleF(0, 0, 180, 10);
                var child = AddGroup(d, panel);
                child.Border = GH_GroupBorder.Blob;
                child.BlobPadding = (50, 50, 50, 50);
                var parent = AddGroup(d, child);
                var incoming = new Obj(1000);
                d.Add(incoming);
                Start(d);

                var point = new Point(95, 5);
                var childBox = child.Attributes.Bounds;
                var parentBox = parent.Attributes.Bounds;
                Assert(childBox.Contains(point) && parentBox.Contains(point)
                    && childBox.Width * childBox.Height > parentBox.Width * parentBox.Height, "invalid Blob fixture");
                switch (action)
                {
                    case "drag":
                        Drag(c, incoming, -910);
                        break;
                    case "GG click":
                        d.Selection.Add(incoming); c.GG();
                        c.Down(point); c.ClickUp(point);
                        break;
                    case "GG hover":
                        d.Selection.AddRange(new IGH_DocumentObject[] { child, parent, incoming });
                        System.Windows.Forms.Control.MousePosition = point; c.GG();
                        break;
                }
                Assert(child.ObjectIDs.Contains(incoming.InstanceGuid) && !parent.ObjectIDs.Contains(incoming.InstanceGuid)
                    && !child.ObjectIDs.Contains(parent.InstanceGuid), $"{action} picked the smaller parent or created a cycle");
            }
        });
        check("Drag start refreshes a Box parent created before its child", () =>
        {
            var (d, c) = Empty();
            var parent = AddGroup(d);
            var first = new Obj();
            var second = new Obj(60);
            var child = AddGroup(d, first, second);
            child.CacheBounds = true;
            parent.AddObject(child.InstanceGuid);
            var incoming = new Obj(1000);
            d.Add(incoming);
            Start(d);
            first.Move(500);
            second.Move(500);

            Drag(c, incoming, -520);

            Assert(parent.ObjectIDs.Contains(incoming.InstanceGuid) && !child.ObjectIDs.Contains(incoming.InstanceGuid),
                "the translated parent strip was missing in the drag-start snapshot");
        });
        check("A bulging Blob child enters and leaves by its content footprint", () =>
        {
            var (d, c) = Empty();
            var destination = AddGroup(d, new Obj(-30, -20), new Obj(210, 20));
            var panel = new Obj(1000);
            panel.Attributes.Bounds = new RectangleF(1000, 0, 180, 10);
            var child = AddGroup(d, panel);
            child.Border = GH_GroupBorder.Blob;
            child.BlobPadding = (50, 50, 50, 50);
            Start(d, scale: 0);
            var destinationBounds = destination.Attributes.Bounds;
            d.Selection.Add(child);

            Drag(c, panel, -1000);
            Assert(destinationBounds.Contains(RectangleF.Inflate(panel.Attributes.Bounds, 10, 10))
                && !destinationBounds.Contains(child.Attributes.Bounds), "invalid Blob entry fixture");
            Assert(destination.ObjectIDs.Contains(child.InstanceGuid), "the bulge blocked an otherwise fitting Blob");

            Drag(c, panel, 250);
            Assert(!destinationBounds.IntersectsWith(RectangleF.Inflate(panel.Attributes.Bounds, 10, 10))
                && destinationBounds.IntersectsWith(child.Attributes.Bounds), "invalid Blob exit fixture");
            Assert(!destination.ObjectIDs.Contains(child.InstanceGuid), "the bulge held a Blob whose contents had left");
        });
        check("A dragged group nests in a Blob child rather than its smaller Box parent", () =>
        {
            var (d, c) = Empty();
            var panel = new Obj();
            panel.Attributes.Bounds = new RectangleF(0, 0, 180, 10);
            var blob = AddGroup(d, panel);
            blob.Border = GH_GroupBorder.Blob;
            blob.BlobPadding = (50, 50, 50, 50);
            var parent = AddGroup(d, blob);
            var member = new Obj(1000);
            var dragged = AddGroup(d, member);
            Start(d);
            d.Selection.Add(dragged);

            Drag(c, member, -910);

            Assert(blob.ObjectIDs.Contains(dragged.InstanceGuid) && !parent.ObjectIDs.Contains(dragged.InstanceGuid),
                "the Box parent took a group that also fits its nested Blob");
        });
        check("A group that exactly fits a destination box nests", () =>
        {
            var (d, c) = Empty();
            var left = new Obj(-500, 100);
            var right = new Obj(-400, 0);
            var child = AddGroup(d, left, right);
            var target = AddGroup(d, new Obj(0, 0), new Obj(100, 100));
            Start(d);
            d.Selection.Add(child);

            c.Down(); left.Move(500); right.Move(500);
            Assert(child.Attributes.Bounds == target.Attributes.Bounds, "the drop boxes did not coincide");
            c.Up();

            Assert(target.ObjectIDs.Contains(child.InstanceGuid), "an equal-sized enclosing destination rejected the child");
        });
        check("A child clears the same parent buffer in one pull or many short pulls", () =>
        {
            foreach (var steps in new[] { 1, 6, 12 })
            {
                var (d, c) = Empty();
                var member = new Obj(60);
                var child = AddGroup(d, member);
                var parent = AddGroup(d, new Obj(0), child);
                Start(d);
                d.Selection.Add(child);

                for (var i = 0; i < steps; i++) Drag(c, member, 120f / steps);

                Assert(child.ObjectIDs.Contains(member.InstanceGuid), "the carried child's own member was removed");
                Assert(!parent.ObjectIDs.Contains(child.InstanceGuid),
                    $"the child still belonged to its parent after {steps} drag(s) to x=180");
            }
        });
        check("A child outside its parent's shrunken outline can transfer", () =>
        {
            var (d, c) = Empty();
            var member = new Obj(20);
            var child = AddGroup(d, member);
            var edge = new Obj(220);
            var parent = AddGroup(d, new Obj(0), child, edge);
            var destination = AddGroup(d, new Obj(140), new Obj(200));
            Start(d);
            d.Selection.Add(edge);
            Drag(c, edge, -175);
            Assert(parent.ObjectIDs.Contains(edge.InstanceGuid), "the inward drag removed the edge member");

            d.Selection.Clear();
            d.Selection.Add(child);
            Drag(c, member, 140);
            Assert(destination.ObjectIDs.Contains(child.InstanceGuid) && !parent.ObjectIDs.Contains(child.InstanceGuid),
                "the parent's stale exit reference kept a child that left its visible outline");
        });
        check("A child inside its parent's grown outline stays protected", () =>
        {
            var (d, c) = Empty();
            var member = new Obj(20);
            var child = AddGroup(d, member);
            var siblingMember = new Obj(60);
            var sibling = AddGroup(d, siblingMember);
            var parent = AddGroup(d, new Obj(0), child, sibling);
            Start(d);
            d.Selection.Add(sibling);
            Drag(c, siblingMember, 45);
            Assert(parent.ObjectIDs.Contains(sibling.InstanceGuid), "the outward sibling drag left the parent");

            var unrelated = AddGroup(d, new Obj(95, -20), new Obj(125, 10));
            d.Selection.Clear();
            d.Selection.Add(child);
            // The child's right edge (131) stays inside the nested sibling's outline (135).
            Drag(c, member, 91);
            Assert(parent.ObjectIDs.Contains(child.InstanceGuid) && !unrelated.ObjectIDs.Contains(child.InstanceGuid),
                "an unrelated overlap took a child still inside its parent's outline");
        });
        check("An unrelated overlapping group cannot steal a child within its parent", () =>
        {
            var (d, c) = Empty();
            var member = new Obj(20);
            var child = AddGroup(d, member);
            var parent = AddGroup(d, new Obj(0, -100), new Obj(200, 100), child);
            var outer = AddGroup(d, parent, new Obj(-100, -150));
            var unrelated = AddGroup(d, new Obj(70, -20), new Obj(150, 20));
            Start(d);
            d.Selection.Add(child);

            Drag(c, member, 80);

            Assert(outer.ObjectIDs.Contains(parent.InstanceGuid) && child.ObjectIDs.Contains(member.InstanceGuid),
                "the test disturbed another link in the subtree");
            Assert(parent.ObjectIDs.Contains(child.InstanceGuid) && !unrelated.ObjectIDs.Contains(child.InstanceGuid),
                "an unrelated overlap took the direct parent link despite full enclosure by the old parent");
        });
    }
}
