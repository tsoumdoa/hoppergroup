using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Undo.Actions;

internal static partial class PolicyTests
{
    private static bool Holds(GH_Group group, Obj member) => group.ObjectIDs.Contains(member.InstanceGuid);

    private static void RunTransfers(Action<string, Action> check)
    {
        RunPendingTransfers(check);
        foreach (var scale in new[] { 0f, 1f, 2f })
            check($"Mixed drags and external moves preserve the hierarchy (Exit Scale {scale})",
                () => ExerciseMixedMoves(scale));

        foreach (var depth in Enumerable.Range(1, 10))
        {
            foreach (var method in new[] { "title", "component", "external" })
            {
                check($"Moving a chain of {depth} groups by {method} keeps every outline visible", () =>
                {
                    using var f = new Fixture();
                    var x = new Obj(0);
                    var chain = new List<GH_Group> { f.Group(x) };
                    while (chain.Count < depth) chain.Add(f.Group(chain.Last()));
                    var source = f.Group(chain.Last(), new Obj(-50, -50));
                    var target = f.Group(new Obj(400, -200), new Obj(800, 200));
                    f.Start();
                    f.Document.Selection.Add(method == "title" ? chain[0] : x);
                    void Move(float dx)
                    {
                        if (method == "external") { x.Move(dx); f.Manager.RefreshAllObjects(); }
                        else f.Drag(x, dx);
                        Assert(Holds(chain[0], x) && chain.Skip(1).Select((g, i) => Holds(g, chain[i])).All(b => b)
                            && chain.All(g => !g.Attributes.Bounds.IsEmpty) && f.Manager.GroupCount == depth + 2,
                            "a wrapper disappeared or a descendant was detached");
                    }
                    Move(600);
                    Assert(!Holds(source, chain.Last()) && Holds(target, chain.Last())
                        && target.ObjectIDs.Count == 3, "transfer did not move just the outermost wrapper");
                    Move(700);
                    Assert(!Holds(target, chain.Last()), "outermost wrapper failed to leave");
                });
            }

            foreach (var group in new[] { true, false })
            {
                check($"Enter and exit every level up to depth {depth} (group: {group})", () =>
                {
                    using var f = new Fixture();
                    var x = new Obj(5000);
                    f.Document.Add(x);
                    Obj moving = group ? f.Group(x) : x;
                    var levels = new List<GH_Group>();
                    for (var i = 0; i < depth; i++)
                    {
                        var level = f.Group(new Obj(-300 * i, -100 - 100 * i), new Obj(200 + 300 * i, 100 + 100 * i));
                        if (i > 0) level.AddObject(levels[i - 1].InstanceGuid);
                        levels.Add(level);
                    }
                    f.Start();
                    f.Document.Selection.Add(moving);
                    void Drop(int index)
                    {
                        f.Drag(x, 100 + 300 * index - x.Attributes.Bounds.X);
                        for (var i = 0; i < depth; i++)
                            Assert(Holds(levels[i], moving) == (i == index)
                                && (!group || !Holds(levels[i], x)) && (i == 0 || Holds(levels[i], levels[i - 1])),
                                $"wrong direct link at level {i} after dropping at {index}");
                        f.Manager.RefreshAllObjects();
                        Assert(f.Manager.LastChangeCount == 0, "Refresh changed an accepted drop");
                    }
                    for (var i = depth - 1; i >= 0; i--) Drop(i);
                    for (var i = 1; i <= depth; i++) Drop(i);
                    Drop(0);
                    Drop(depth);
                });
            }
        }

        foreach (var isGroup in new[] { true, false })
        {
            foreach (var sibling in new[] { true, false })
            {
                check($"A one-unit overhang respects the buffer except for a sibling (group: {isGroup}, sibling: {sibling})", () =>
                {
                    using var f = new Fixture();
                    var x = new Obj(100);
                    Obj moving = isGroup ? f.Group(x) : x;
                    var source = f.Group(new Obj(0, -40), new Obj(200, 40), moving);
                    var overlap = f.Group(new Obj(115, -25), new Obj(350, 25));
                    if (sibling) f.Group(source, overlap);
                    f.Start();
                    f.Document.Selection.Add(moving);
                    f.Drag(x, isGroup ? 101 : 116);
                    Assert(Holds(source, moving) != sibling && Holds(overlap, moving) == sibling,
                        "a buffered exit mistook an overlap for an explicit sibling or blocked a sibling");
                    f.Drag(x, 90);
                    Assert(!Holds(source, moving) && Holds(overlap, moving), "full exit failed to transfer");
                });

                check($"Nearest enclosing ancestor outranks unrelated hits (group: {isGroup}, nested target: {sibling})", () =>
                {
                    using var f = new Fixture();
                    var x = new Obj(50);
                    Obj moving = isGroup ? f.Group(x) : x;
                    var source = f.Group(new Obj(0, -45), new Obj(100, 45), moving);
                    var middle = f.Group(source, new Obj(180, 80));
                    var outer = f.Group(middle, new Obj(-100, -180), new Obj(900, 180));
                    var related = sibling ? f.Group(new Obj(300, -140), new Obj(700, 140)) : outer;
                    if (sibling) outer.AddObject(related.InstanceGuid);
                    var unrelated = f.Group(new Obj(400, -50), new Obj(600, 50));
                    f.Start();
                    f.Document.Selection.Add(moving);
                    f.Drag(x, 450);
                    Assert(!Holds(source, moving) && !Holds(middle, moving) && Holds(related, moving)
                        && !Holds(unrelated, moving), "the item escaped its enclosing hierarchy");
                });
            }
        }

        foreach (var title in new[] { true, false })
        {
            check($"A two-leaf child can leave a parent with one stationary component (title: {title})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(40);
                var child = f.Group(x, y);
                var parent = f.Group(new Obj(-60), child);
                var target = f.Group(new Obj(400, -120), new Obj(700, 120));
                f.Start();
                if (title) f.Document.Selection.Add(child);
                else f.Document.Selection.AddRange(new[] { x, y });
                f.Canvas.Down(); x.Move(500); y.Move(500); f.Canvas.Up();
                Assert(!Holds(parent, child) && Holds(target, child) && Holds(child, x) && Holds(child, y),
                    "a majority inside the child incorrectly carried its stationary ancestor");
            });
        }

        check("Alternating outward drags followed by Refresh leave both members in their child", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var b = new Obj(65);
            a.Attributes.Bounds = new RectangleF(0, 0, 60, 45);
            b.Attributes.Bounds = new RectangleF(65, 0, 60, 45);
            var child = f.Group(a, b);
            var outer = f.Group(new Obj(-90, -60), child, new Obj(650, 60));
            f.Start();
            foreach (var (member, dx) in new[] { (b, 90), (a, 220), (b, 130) })
            {
                f.Document.Selection.Clear(); f.Document.Selection.Add(member);
                f.Drag(member, dx);
                Assert(child.ObjectIDs.Count == 2, "a move inside the buffer was rejected");
            }
            for (var i = 0; i < 2; i++)
            {
                f.Manager.RefreshAllObjects();
                Assert(Holds(child, a) && Holds(child, b) && !Holds(outer, a) && !Holds(outer, b)
                    && f.Manager.LastChangeCount == 0 && f.Document.UndoServer.UndoCount == 0,
                    "Refresh flattened a settled group");
            }
        });
        check("Refresh preserves a resized sole member and a stationary direct member over a child", () =>
        {
            using var f = new Fixture();
            var x = new Obj(0); var child = f.Group(x);
            var y = new Obj(100);
            var outer = f.Group(child, y);
            f.Start();
            x.Attributes.Bounds = new RectangleF(0, 0, 360, 10);
            f.Manager.RefreshAllObjects();
            Assert(Holds(child, x) && Holds(outer, y) && !Holds(child, y) && f.Manager.LastChangeCount == 0,
                "layout-only change counted as an exit or a transfer");
        });
        foreach (var mode in new[] { "placement", "Refresh", "drag" })
        {
            check($"A prior inward nudge leaves no stale destination during {mode}", () =>
            {
                using var f = new Fixture();
                var edge = new Obj(1000);
                var group = f.Group(new Obj(0), edge);
                var incoming = new Obj(mode == "drag" ? 1500 : 600);
                if (mode != "placement") f.Document.Add(incoming);
                f.Start();
                edge.Move(-900);
                if (mode == "placement") f.Document.AddWithUndo(incoming);
                else if (mode == "drag") f.Drag(incoming, -900);
                else f.Manager.RefreshAllObjects();
                Assert(Holds(group, edge) && !Holds(group, incoming) && f.Manager.LastChangeCount == 0,
                    "a prior keyboard move left a destination in empty space");
            });
        }
        check("A departing member of a manually edited child cannot capture a stationary parent member", () =>
        {
            using var f = new Fixture();
            var edge = new Obj(60); var stationary = new Obj(500); var extra = new Obj(30);
            var child = f.Group(new Obj(0), edge);
            var parent = f.Group(child, stationary);
            f.Document.Add(extra);
            f.Start();
            child.AddObject(extra.InstanceGuid);
            edge.Move(800);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(child, edge) && !Holds(child, stationary) && Holds(parent, stationary)
                && Holds(child, extra) && f.Manager.LastChangeCount == 1,
                "the departing member stretched the edited child around a stationary component");
        });
        foreach (var nested in new[] { false, true })
        {
            check($"A member can leave just after its group moves externally into another group (nested: {nested})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(60);
                Obj leaving = nested ? f.Group(y) : y;
                var group = f.Group(x, leaving);
                var source = f.Group(new Obj(-100), group);
                var target = f.Group(new Obj(400, -100), new Obj(700, 100));
                f.Start();
                x.Move(500); y.Move(500);
                f.Document.Selection.Add(leaving);
                f.Drag(y, 500);
                Assert(Holds(target, group) && !Holds(source, group) && !Holds(group, leaving)
                    && Holds(group, x) && (!nested || Holds((GH_Group)leaving, y)),
                    "the later drag changed the earlier group landing");
            });
        }
        check("An empty child does not veto a selected component majority", () =>
        {
            using var f = new Fixture();
            var x = new Obj(0); var y = new Obj(60);
            var source = f.Group(x, y, new Obj(100), f.Group());
            f.Start();
            f.Document.Selection.AddRange(new[] { x, y });
            f.Canvas.Down(); x.Move(500); y.Move(500); f.Canvas.Up();
            Assert(Holds(source, x) && Holds(source, y), "empty child changed the majority calculation");
        });
        check("Undoing an unrelated placement keeps pasted objects independent", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(60));
            var pasted = new Obj(30);
            f.Start();
            f.Document.AddBatch(pasted, new Obj(1000));
            var add = f.Document.AddWithUndo(new Obj(2000));
            add.Undo(f.Document);
            f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, pasted) && f.Manager.LastChangeCount == 0, "Undo grouped a stationary paste");
            f.Drag(pasted, 5);
            Assert(Holds(group, pasted), "Undo prevented a later drag from joining");
        });
        check("Pasting a group preserves its links without capturing a loose neighbor", () =>
        {
            using var f = new Fixture();
            f.Start();
            var a = new Obj(0); var b = new Obj(100); var loose = new Obj(50);
            var group = new GH_Group(f.Document);
            group.AddObject(a.InstanceGuid);
            group.AddObject(b.InstanceGuid);
            f.Document.AddBatch(a, b, group, loose);
            f.Manager.RefreshAllObjects();
            Assert(Holds(group, a) && Holds(group, b) && !Holds(group, loose),
                "Refresh changed the pasted memberships");
            f.Drag(loose, 10);
            Assert(Holds(group, loose), "a subsequent drag missed the pasted group");
        });
        foreach (var switchDocument in new[] { false, true })
        {
            check($"A click or interrupted gesture cannot place a component (switch document: {switchDocument})", () =>
            {
                using var f = new Fixture();
                var group = f.Group(new Obj(0), new Obj(100));
                f.Start();
                var incoming = new Obj(30);
                f.Document.Add(incoming);
                f.Canvas.Down();
                incoming.Move(5);
                if (switchDocument)
                {
                    f.Canvas.ChangeDocument(new GH_Document());
                    f.Canvas.ChangeDocument(f.Document);
                    f.Canvas.Up();
                }
                else f.Canvas.ClickUp();
                Assert(!Holds(group, incoming), "a stale gesture or same-point click counted as a drag");
                f.Drag(incoming, 10);
                Assert(Holds(group, incoming), "the next drag was ignored");
            });
        }
        check("Finishing a duplicate after insertion does not count as a drag", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(100));
            var other = new Obj(1000);
            f.Document.Add(other);
            f.Start();
            f.Canvas.Down();
            var copy = new Obj(500);
            f.Document.Add(copy);
            copy.Move(-450);
            f.Document.Selection.Add(copy);
            f.Canvas.Up();
            f.Drag(other, 20);
            f.Manager.RefreshAllObjects();
            Assert(!Holds(group, copy), "a delayed insertion pivot became an external move");
            f.Drag(copy, 10);
            Assert(Holds(group, copy), "a later drag inside the same group was ignored");
        });
        check("Unlocking a destination makes it eligible for a stationary outside object on Refresh", () =>
        {
            using var f = new Fixture();
            var group = f.Group(new Obj(0), new Obj(100));
            group.NickName = "[lock]";
            f.Start();
            var incoming = new Obj(50);
            f.Document.AddWithUndo(incoming);
            Assert(!Holds(group, incoming), "locked group received a placement");
            group.NickName = "Inputs";
            f.Manager.RefreshAllObjects();
            Assert(Holds(group, incoming), "newly eligible group ignored the placement");
        });
        check("Dragging one of two groups sharing a sole member leaves both visible", () =>
        {
            using var f = new Fixture();
            var x = new Obj(0); var y = new Obj(50);
            var first = f.Group(x); var other = f.Group(x, y);
            f.Start();
            f.Document.Selection.Add(other);
            f.Canvas.Down(); x.Move(500); y.Move(500); f.Canvas.Up();
            Assert(Holds(first, x) && Holds(other, x) && Holds(other, y) && f.Manager.GroupCount == 2,
                "a shared group disappeared");
        });
        foreach (var reverse in new[] { false, true })
        {
            check($"An expanding group cannot capture another drop on the next Refresh (reverse: {reverse})", () =>
            {
                using var f = new Fixture();
                var edge = new Obj(60); var incoming = new Obj(1000);
                var source = f.Group(new Obj(0), edge);
                if (reverse) f.Group();
                f.Document.Add(incoming);
                if (reverse) f.Document.Objects.Reverse();
                f.Start();
                f.Document.Selection.AddRange(new[] { edge, incoming });
                f.Canvas.Down(); edge.Move(50); incoming.Move(-902); f.Canvas.Up();
                Assert(Holds(source, edge) && !Holds(source, incoming), "a live outline replaced the drag-start outline");
                f.Manager.RefreshAllObjects();
                Assert(!Holds(source, incoming) && f.Manager.LastChangeCount == 0,
                    "Refresh reinterpreted an already accepted outside drop");
                var unrelated = f.Group(new Obj(2000));
                f.Manager.RefreshAllObjects();
                Assert(!Holds(source, incoming), "unrelated group creation changed an outside drop");
                var extra = new Obj(2010); f.Document.Add(extra); unrelated.AddObject(extra.InstanceGuid);
                f.Manager.RefreshAllObjects();
                Assert(!Holds(source, incoming), "an unrelated membership edit changed an outside drop");
                f.Drag(incoming, -5);
                Assert(Holds(source, incoming), "a fresh drop ignored the new outline");
            });

            check($"Split moves ignore empty subgroups and preserve an anchor before assigning targets (reverse: {reverse})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(50);
                var empty = f.Group();
                var source = f.Group(empty, x, y);
                var target = f.Group(new Obj(350, -30), new Obj(1100, 30));
                if (reverse) f.Document.Objects.Reverse();
                f.Start();
                f.Canvas.Down(); x.Move(1000); y.Move(400); f.Canvas.Up();
                Assert(Holds(source, empty) && Holds(source, y) && !Holds(source, x) &&
                    !Holds(target, y) && Holds(target, x) && f.Manager.LastChangeCount == 2,
                    "last visible member disappeared or was also added to the destination");
            });
        }
        check("Two pending groups moved onto each other cannot create reciprocal links on an unrelated drag", () =>
        {
            using var f = new Fixture();
            var x = new Obj(0); var y = new Obj(1000);
            var one = f.Group(x); var two = f.Group(y);
            var unrelated = new Obj(3000); f.Document.Add(unrelated);
            // Pin the outlines so a faulty cycle reports a failure instead of overflowing the stack.
            one.Attributes.Compute = () => RectangleF.Inflate(x.Attributes.Bounds, 10, 10);
            two.Attributes.Compute = () => RectangleF.Inflate(y.Attributes.Bounds, 10, 10);
            f.Start();
            x.Move(500); y.Move(-500);
            f.Drag(unrelated, 20);
            Assert(one.ObjectIDs.SequenceEqual(new[] { x.InstanceGuid }) &&
                two.ObjectIDs.SequenceEqual(new[] { y.InstanceGuid }), "co-moving groups nested in each other");
        });
        check("A nearby sibling outranks a smaller cousin while the source buffer still overlaps", () =>
        {
            using var f = new Fixture();
            var x = new Obj(100);
            var source = f.Group(new Obj(0, -40), new Obj(200, 40), x);
            var sibling = f.Group(new Obj(150, -25), new Obj(350, 25));
            var middle = f.Group(source, sibling);
            var cousin = f.Group(new Obj(205, -5), new Obj(240, 5));
            f.Group(middle, cousin);
            f.Start();
            f.Drag(x, 116);
            Assert(Holds(sibling, x) && !Holds(cousin, x) && !Holds(source, x),
                "a smaller cousin captured the drop while it still fit the closer ancestor");
        });
        foreach (var group in new[] { false, true })
        {
            check($"An enlarged stationary child preserves its parent's full padding (group: {group})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(100);
                Obj moving = group ? f.Group(x) : x;
                var child = f.Group(y);
                var parent = f.Group(moving, child);
                var sibling = f.Group(new Obj(175, -50), new Obj(210, 50));
                f.Group(parent, sibling);
                f.Start();
                f.Document.Selection.Add(child);
                f.Drag(y, 65);
                var frozen = parent.Attributes.Bounds;
                f.Document.Selection.Clear();
                f.Document.Selection.Add(moving);
                f.Drag(x, group ? 175 : 183);
                Assert(frozen.Contains(moving.Attributes.Bounds) && Holds(parent, moving) && !Holds(sibling, moving),
                    "a sibling took a member that still fit the enlarged parent's outline");
            });
        }
        foreach (var depth in new[] { 1, 5 })
        foreach (var scale in new[] { 0, 1 })
        {
            check($"Stationary padding survives {depth} nested levels at Exit Scale {scale}", () =>
            {
                using var f = new Fixture();
                var x = new Obj(0); var y = new Obj(100);
                var child = f.Group(y);
                for (var i = 1; i < depth; i++) child = f.Group(child);
                var parent = f.Group(x, child);
                var drop = depth == 5 ? 245 : scale == 0 ? 143 : 223;
                var overlap = f.Group(new Obj(drop - 15, -50), new Obj(drop + 30, 50));
                f.Start(scale);
                f.Document.Selection.Add(child);
                f.Drag(y, depth == 5 ? 85 : scale == 0 ? 25 : 65);
                f.Document.Selection.Clear();
                f.Document.Selection.Add(x);
                f.Drag(x, drop);
                Assert(Holds(parent, child) && Holds(parent, x) && !Holds(overlap, x),
                    "a nested child's missing padding shortened the exit zone");
            });
        }
        foreach (var commonParent in new[] { false, true })
        foreach (var steps in new[] { 1, 3, 6, 12 })
        {
            check($"Ancestor cannot stretch to capture a departing component ({steps} pulls, related: {commonParent})", () =>
            {
                using var f = new Fixture();
                var x = new Obj(60);
                var source = f.Group(new Obj(0), x);
                var middle = f.Group(source, new Obj(-50));
                var target = f.Group(new Obj(100, -40), new Obj(200, 40));
                if (commonParent) f.Group(middle, target);
                f.Start();
                f.Document.Selection.Add(x);
                for (var i = 0; i < steps; i++) f.Drag(x, 60f / steps);
                Assert(Holds(target, x) && !Holds(source, x) && !Holds(middle, x),
                    "the growing ancestor blocked the intended destination");
            });
        }
        foreach (var steps in new[] { 1, 12, 24 })
        {
            check($"A sibling transfer reaches the same destination in {steps} pulls", () =>
            {
                using var f = new Fixture();
                var x = new Obj(100); var child = f.Group(x);
                var source = f.Group(new Obj(0, -40), new Obj(200, 40), child);
                var target = f.Group(new Obj(210, -25), new Obj(350, 25));
                f.Group(source, target);
                f.Start();
                f.Document.Selection.Add(child);
                for (var i = 0; i < steps; i++) f.Drag(x, 120f / steps);
                Assert(!Holds(source, child) && Holds(target, child) && Holds(child, x),
                    "a stretched source hid the sibling destination");
            });
        }
        check("A split move can replace every direct member when a new one enters", () =>
        {
            using var f = new Fixture();
            var x = new Obj(0); var y = new Obj(50); var arrival = new Obj(1000);
            var source = f.Group(x, y);
            f.Document.Add(arrival);
            f.Start();
            f.Canvas.Down(); x.Move(-500); y.Move(500); arrival.Move(-975); f.Canvas.Up();
            Assert(source.ObjectIDs.SequenceEqual(new[] { arrival.InstanceGuid }) && f.Manager.LastChangeCount == 3,
                "the replacement did not count as a visible member");
        });
        check("An exit cancelled to protect one group cannot empty another through a cancelled arrival", () =>
        {
            using var f = new Fixture();
            var a = new Obj(0); var b = new Obj(50); var c = new Obj(200); var d = new Obj(250);
            var first = f.Group(a, b); var second = f.Group(c, d);
            f.Start();
            f.Canvas.Down(); a.Move(215); b.Move(-700); c.Move(300); d.Move(700); f.Canvas.Up();
            Assert(first.ObjectIDs.SequenceEqual(new[] { a.InstanceGuid }) &&
                second.ObjectIDs.SequenceEqual(new[] { c.InstanceGuid }), "a cancelled transfer left a group empty");
        });
        check("A locked wrapper can travel intact without losing a shared link to its child", () =>
        {
            using var f = new Fixture();
            var x = new Obj(50);
            var child = f.Group(x); var locked = f.Group(child); locked.NickName = "[lock]";
            var other = f.Group(new Obj(0), child);
            var target = f.Group(new Obj(400, -80), new Obj(700, 80));
            f.Start();
            f.Document.Selection.Add(child);
            f.Drag(x, 450);
            Assert(Holds(locked, child) && !Holds(other, child) && Holds(target, locked)
                && !Holds(target, child) && !Holds(target, x), "a locked or shared link was mishandled");
        });
        check("A nested transfer records both groups before writing, and Undo and Redo preserve the chain", () =>
        {
            using var f = new Fixture();
            var x = new Obj(50);
            var child = f.Group(x); var wrapper = f.Group(child);
            var source = f.Group(wrapper, new Obj(0));
            var target = f.Group(new Obj(400, -100), new Obj(600, 100));
            f.Start();
            var undo = new Grasshopper.Kernel.Undo.GH_UndoRecord();
            bool original = true;
            f.Document.UndoUtil.Recorded = (_, group) =>
            {
                original &= Holds(source, wrapper) && !Holds(target, wrapper);
                undo.AddAction(new GH_GenericObjectAction(group));
            };
            f.Document.Selection.Add(child);
            f.Canvas.Down(); f.Document.UndoServer.UndoNames.Insert(0, "Drag"); x.Move(450); f.Canvas.Up();
            Assert(original && undo.Actions.Count == 2 && f.Document.UndoServer.UndoNames.SequenceEqual(new[] { "Drag" }),
                "membership changed before the complete undo snapshot or became multiple records");
            for (var i = 0; i < 2; i++)
            {
                undo.Undo(f.Document); x.Move(-450); f.Document.RaiseUndoStateChanged(GH_UndoOperation.Undo);
                f.Manager.RefreshAllObjects();
                Assert(Holds(source, wrapper) && !Holds(target, wrapper) && Holds(wrapper, child) &&
                    Holds(child, x) && f.Manager.LastChangeCount == 0, "Undo lost the original hierarchy");
                undo.Redo(f.Document); x.Move(450); f.Document.RaiseUndoStateChanged(GH_UndoOperation.Redo);
                f.Manager.RefreshAllObjects();
                Assert(!Holds(source, wrapper) && Holds(target, wrapper) && Holds(wrapper, child) &&
                    Holds(child, x) && f.Manager.LastChangeCount == 0, "Redo lost the destination hierarchy");
            }
        });
    }

    private static void ExerciseMixedMoves(float scale)
    {
        using var f = new Fixture();
        var random = new Random(2718);
        var groups = new List<GH_Group>();
        for (var i = 0; i < 4; i++)
        {
            var left = 300 * i;
            var child = f.Group(new Obj(left), new Obj(left + 50));
            var parent = f.Group(child, new Obj(left - 40, -50), new Obj(left + 150, 50));
            groups.Add(child);
            groups.Add(parent);
        }
        groups.Add(f.Group(groups[1], groups[3]));
        groups.Add(f.Group(groups[5], groups[7]));
        groups.Add(f.Group(groups[8], groups[9]));
        groups[3].AddObject(groups[0].InstanceGuid);
        groups[4].NickName = "[lock]";
        var lockedMembers = groups[4].ObjectIDs.ToArray();
        var objects = f.Document.Objects.Cast<Obj>().ToArray();
        var index = objects.ToDictionary(o => o.InstanceGuid);
        f.Start(scale);

        for (var step = 0; step < 150; step++)
        {
            var selected = objects[random.Next(objects.Length)];
            var dx = random.Next(-600, 601);
            var dy = random.Next(-50, 51);
            var external = step % 3 == 0;
            var moved = new HashSet<Guid>();
            void Move(Obj obj)
            {
                if (!moved.Add(obj.InstanceGuid)) return;
                if (obj is GH_Group group)
                {
                    foreach (var id in group.ObjectIDs) Move(index[id]);
                    return;
                }
                obj.Move(dx);
                obj.Attributes.Pivot = new PointF(obj.Attributes.Pivot.X, obj.Attributes.Pivot.Y + dy);
                var box = obj.Attributes.Bounds;
                box.Offset(0, dy);
                obj.Attributes.Bounds = box;
            }
            f.Document.Selection.Clear();
            f.Document.Selection.Add(selected);
            if (!external) f.Canvas.Down();
            Move(selected);
            if (external) f.Manager.RefreshAllObjects(); else f.Canvas.Up();

            Assert(f.Manager.DebugLog.Length == 0 && f.Manager.GroupCount == groups.Count
                && groups.All(g => g.ObjectIDs.Count > 0 && g.ObjectIDs.Distinct().Count() == g.ObjectIDs.Count)
                && groups[4].ObjectIDs.SequenceEqual(lockedMembers), $"lost, duplicated or locked link at step {step}");
            var undoCount = f.Document.UndoServer.UndoCount;
            f.Manager.RefreshAllObjects();
            Assert(f.Manager.LastChangeCount == 0 && f.Document.UndoServer.UndoCount == undoCount
                && f.Manager.DebugLog.Length == 0, $"Refresh repeated a settled move at step {step}");
        }
    }
}
