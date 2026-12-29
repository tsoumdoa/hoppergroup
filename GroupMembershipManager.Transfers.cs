using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;

namespace HopperGroup
{
    internal sealed partial class GroupMembershipManager
    {
        // Freeze geometry and parent links per gesture. A pending move can
        // precede the drag, but both share one set of host undo snapshots.
        private sealed class MembershipPlan
        {
            private readonly Dictionary<Guid, IGH_DocumentObject> _objects;
            private readonly Dictionary<Guid, GroupRegion> _before;
            private readonly Dictionary<Guid, GroupRegion> _live;
            private Dictionary<Guid, GroupRegion> _landing;
            private readonly Dictionary<Guid, RectangleF> _exits;
            private readonly float _scale;
            private readonly SelectionContext _carried;
            private readonly SelectionContext _destinations;
            private ILookup<Guid, GroupRegion> _parents;
            private readonly Dictionary<Guid, HashSet<Guid>> _ancestors = new Dictionary<Guid, HashSet<Guid>>();
            private readonly Dictionary<Guid, Transfer> _changes = new Dictionary<Guid, Transfer>();

            private sealed class Transfer
            {
                public readonly List<GH_Group> RemoveFrom = new List<GH_Group>();
                public GH_Group AddTo;
            }

            public MembershipPlan(Dictionary<Guid, IGH_DocumentObject> objects,
                Dictionary<Guid, GroupRegion> before, IEnumerable<GroupRegion> live,
                Dictionary<Guid, RectangleF> exits, float scale, HashSet<Guid> moved,
                SelectionContext carried, SelectionContext destinations)
            {
                _objects = objects;
                _live = live.ToDictionary(g => g.Id);
                _before = _live.Values.ToDictionary(g => g.Id, g =>
                    before.TryGetValue(g.Id, out var old) && ReferenceEquals(g.Group, old.Group) ? old : g);
                _landing = _before;
                _parents = ParentLinks().ToLookup(link => link.member, link => link.parent);
                _exits = new Dictionary<Guid, RectangleF>(exits);
                _scale = scale;
                _carried = carried;
                _destinations = destinations;

                // Extend the durable reference only with stationary leaves. Neither
                // a pending script move nor a dragged descendant may extend its own exit.
                if (moved.Count == 0) return;
                var affected = new HashSet<Guid>(moved.SelectMany(id => Ancestors(id)));
                var stationary = RemainingBounds(affected, (_, id) => moved.Contains(id), null);
                foreach (var id in affected)
                {
                    if (!carried.IsCarriedGroup(id) && !stationary[id].IsEmpty)
                        _exits[id] = RectangleF.Union(Reference(_before[id]), stationary[id]);
                }
            }

            // Rebuild only affected branches. Each Box contributes padding at its
            // own level. Keep the host outline for an untouched child, including
            // the smaller content footprint that a Blob contributes to its parent.
            private Dictionary<Guid, RectangleF> RemainingBounds(HashSet<Guid> affected,
                Func<GH_Group, Guid, bool> exclude, MovementSnapshot snapshot)
            {
                var result = new Dictionary<Guid, RectangleF>();
                RectangleF Measure(Guid id)
                {
                    if (result.TryGetValue(id, out var cached)) return cached;
                    result[id] = RectangleF.Empty; // guard against malformed cycles
                    var group = _live[id].Group;
                    var bounds = RectangleF.Empty;
                    foreach (var member in group.ObjectIDs)
                    {
                        if (exclude(group, member) || !_objects.TryGetValue(member, out var obj)) continue;
                        RectangleF box;
                        if (obj is GH_Group)
                        {
                            if (!_live.TryGetValue(member, out var child)) continue;
                            if (affected.Contains(member)) box = Measure(member);
                            else box = snapshot?.Footprint(child) ?? NestedFootprint(child);
                        }
                        else
                        {
                            if (!IsManagedObject(obj)) continue;
                            box = obj.Attributes.Bounds;
                            if (snapshot != null && snapshot.ObjectPositions.TryGetValue(member, out var start))
                            {
                                var end = GetMovementPosition(obj);
                                box.Offset(start.X - end.X, start.Y - end.Y);
                            }
                        }
                        if (!box.IsEmpty) bounds = bounds.IsEmpty ? box : RectangleF.Union(bounds, box);
                    }
                    if (!bounds.IsEmpty) bounds.Inflate(GroupBoxPadding, GroupBoxPadding);
                    return result[id] = bounds;
                }
                foreach (var id in affected) Measure(id);
                return result;
            }

            private IEnumerable<(Guid member, GroupRegion parent)> ParentLinks()
            {
                foreach (var parent in _before.Values)
                    foreach (var member in parent.Group.ObjectIDs)
                        if (!_changes.TryGetValue(member, out var change) || !change.RemoveFrom.Contains(parent.Group))
                            yield return (member, parent);
                foreach (var change in _changes)
                    if (change.Value.AddTo != null)
                        yield return (change.Key, _before[change.Value.AddTo.InstanceGuid]);
            }

            public void FreezeLandingRegions(MovementSnapshot snapshot)
            {
                var shrinking = new HashSet<Guid>();
                foreach (var parent in _changes.Values.SelectMany(change => change.RemoveFrom))
                {
                    shrinking.Add(parent.InstanceGuid);
                    shrinking.UnionWith(Ancestors(parent.InstanceGuid));
                }
                var remaining = RemainingBounds(shrinking, (parent, member) =>
                    _changes.TryGetValue(member, out var change) && change.RemoveFrom.Contains(parent), snapshot);
                _landing = _live.Values.ToDictionary(g => g.Id, g =>
                {
                    if (remaining.TryGetValue(g.Id, out var bounds)) return new GroupRegion(g.Group, bounds);
                    if (snapshot != null && snapshot.GroupBounds.TryGetValue(g.Id, out bounds))
                        return new GroupRegion(g.Group, bounds);
                    return g;
                });

                // The next gesture sees the earlier transfer's parent links too.
                // Keep host membership untouched until every undo snapshot is taken.
                if (_changes.Count > 0)
                {
                    _parents = ParentLinks().ToLookup(link => link.member, link => link.parent);
                    _ancestors.Clear();
                }
            }

            private RectangleF Reference(GroupRegion group) =>
                _exits.TryGetValue(group.Id, out var bounds) ? bounds : group.Bounds;

            // Use explicit links, including shared parents and locked branches.
            // Geometric overlap alone never makes two groups siblings.
            private HashSet<Guid> Ancestors(Guid id)
            {
                if (_ancestors.TryGetValue(id, out var result)) return result;
                result = new HashSet<Guid>();
                var pending = new Stack<Guid>();
                pending.Push(id);
                while (pending.Count > 0)
                {
                    foreach (var parent in _parents[pending.Pop()])
                        if (parent.Id != id && result.Add(parent.Id)) pending.Push(parent.Id);
                }
                return _ancestors[id] = result;
            }

            private GroupRegion Innermost(IEnumerable<GroupRegion> hits) =>
                FindInnermostGroup(hits, (group, other) => Ancestors(other).Contains(group.InstanceGuid));

            public void PlaceComponent(IGH_DocumentObject obj, SelectionContext motion) =>
                Place(obj.InstanceGuid, obj.Attributes.Bounds, false, motion);

            public void RefreshComponent(IGH_DocumentObject obj, SelectionContext motion,
                Dictionary<Guid, long> edits, long? placedAt)
            {
                IEnumerable<GroupRegion> EditedTargets()
                {
                    foreach (var edit in edits)
                        if (edit.Value > placedAt.GetValueOrDefault() && _before.TryGetValue(edit.Key, out var region))
                            yield return region;
                }

                // Refresh may descend into a manually edited child. A stationary
                // member cannot exit because of a stale baseline or a layout resize.
                if (_parents.Contains(obj.InstanceGuid))
                {
                    if (edits.Count == 0) return;
                    var parents = _parents[obj.InstanceGuid].ToList();
                    if (parents.Any(g => IsAutoLocked(g.Group) || motion.IsCarriedGroup(g.Id))) return;
                    var center = GroupPlacementGeometry.Center(obj.Attributes.Bounds);
                    var child = Innermost(EditedTargets().Select(g => _landing[g.Id]).Where(g => !IsAutoLocked(g.Group) && g.Bounds.Contains(center)
                        && parents.All(parent => Ancestors(g.Id).Contains(parent.Id))));
                    if (child != null)
                    {
                        var transfer = new Transfer { AddTo = child.Group };
                        transfer.RemoveFrom.AddRange(parents.Select(g => g.Group));
                        _changes.Add(obj.InstanceGuid, transfer);
                    }
                    return;
                }
                // A previously accepted outside drop may enter a new, unlocked or
                // manually edited group, never an unchanged group elsewhere.
                if (!placedAt.HasValue) PlaceComponent(obj, motion);
                else if (edits.Count > 0) Place(obj.InstanceGuid, obj.Attributes.Bounds, false, motion, EditedTargets());
            }

            public void PlaceGroups(SelectionContext native, bool prior, MovementSnapshot snapshot = null)
            {
                foreach (var group in _live.Values)
                {
                    if (!_carried.IsCarriedGroup(group.Id)) continue;
                    var earlierMove = !native.IsCarriedGroup(group.Id);
                    if (earlierMove != prior) continue;
                    // A native drag can stretch a previously translated group
                    // around a departing member. Its earlier landing is already fixed.
                    var box = snapshot?.Footprint(group) ?? NestedFootprint(group);
                    Place(group.Id, box, true, prior ? _carried : native);
                }
            }

            private void Place(Guid id, RectangleF box, bool isGroup, SelectionContext motion,
                IEnumerable<GroupRegion> eligible = null)
            {
                var center = GroupPlacementGeometry.Center(box);
                bool Fits(RectangleF region) => isGroup
                    ? GroupPlacementGeometry.ContainsRectangle(region, box)
                    : region.Contains(center);
                bool InExit(RectangleF region)
                {
                    var expanded = GroupPlacementGeometry.ExitBounds(region, box, _scale);
                    return isGroup ? expanded.IntersectsWith(box) : expanded.Contains(center);
                }

                var current = _parents[id].ToList();
                var held = new List<GroupRegion>();
                var transfer = new Transfer();
                var fixedParent = false;
                foreach (var parent in current)
                {
                    if (IsAutoLocked(parent.Group) || motion.IsCarriedGroup(parent.Id))
                        fixedParent = true;
                    else if (InExit(Reference(parent)) && InExit(_landing[parent.Id].Bounds))
                        held.Add(parent);
                    else
                        transfer.RemoveFrom.Add(parent.Group);
                }

                // A retained moving or locked link also prevents flattening the
                // member into an ancestor. It can still leave other stationary parents.
                if (!fixedParent)
                {
                    bool Permits(GroupRegion parent, Guid candidate)
                    {
                        if (Ancestors(candidate).Contains(parent.Id)) return true;
                        // Short pulls can grow the current outline around the
                        // dragged item. Use the same two limits as the exit test.
                        if ((Fits(_landing[parent.Id].Bounds) && Fits(Reference(parent)))
                            || Ancestors(parent.Id).Contains(candidate)) return false;
                        // Outside the outline but still in its buffer: permit an
                        // intentional transfer to another branch of this hierarchy.
                        return Ancestors(parent.Id).Overlaps(Ancestors(candidate));
                    }

                    var hits = new List<GroupRegion>();
                    foreach (var group in eligible ?? _before.Values)
                    {
                        if (group.Id == id || IsAutoLocked(group.Group) || current.Contains(group)) continue;
                        var moving = _destinations.IsCarriedGroup(group.Id);
                        // A prior script move and a native drag are separate gestures.
                        // Never let two roots of the same gesture target one another.
                        var region = moving ? _live[group.Id] : _landing[group.Id];
                        if (!Fits(region.Bounds)) continue;
                        // An ancestor may have stretched around this same item
                        // over earlier short pulls. That extra space cannot make
                        // it a destination or keep the item in its branch.
                        if (current.Count > 0 && Ancestors(id).Contains(group.Id)
                            && !Fits(Reference(group))) continue;
                        if (isGroup && (motion.IsCarriedGroup(group.Id)
                            || Ancestors(group.Id).Contains(id)
                            || Ancestors(group.Id).Any(motion.IsCarriedGroup))) continue;
                        if (held.All(parent => Permits(parent, group.Id))) hits.Add(region);
                    }

                    // The closest enclosing ancestor and its actual descendants
                    // have priority over any smaller, unrelated overlap.
                    if (current.Count > 0 && hits.Count > 0)
                    {
                        // A buffered source can rule out adding to the ancestor
                        // itself, but that ancestor still defines the sibling branch.
                        var scope = Innermost(Ancestors(id).Select(key => _landing[key])
                            .Where(g => !current.Contains(_before[g.Id]) && !IsAutoLocked(g.Group)
                                && !motion.IsCarriedGroup(g.Id) && Fits(g.Bounds) && Fits(Reference(g))));
                        if (scope != null)
                            hits.RemoveAll(g => g.Id != scope.Id && !Ancestors(g.Id).Contains(scope.Id));
                    }
                    var target = Innermost(hits);
                    if (target != null)
                    {
                        transfer.RemoveFrom.AddRange(held.Select(g => g.Group));
                        transfer.AddTo = target.Group;
                    }
                }
                if (transfer.AddTo != null || transfer.RemoveFrom.Count > 0) _changes.Add(id, transfer);
            }

            public void ProtectLastMembers(Dictionary<Guid, PointF> previous)
            {
                // A split move can pull every direct member in a different direction.
                // Keep the least displaced visible one, with original membership order
                // breaking ties. Empty subgroups and dangling IDs cannot anchor a group.
                float Displacement(Guid id)
                {
                    var member = _objects[id];
                    PointF start, end;
                    if (member is GH_Group)
                    {
                        start = GroupPlacementGeometry.Center(_before[id].Bounds);
                        end = GroupPlacementGeometry.Center(_live[id].Bounds);
                    }
                    else
                    {
                        if (!previous.TryGetValue(id, out start)) return float.MaxValue;
                        end = GetMovementPosition(member);
                    }
                    return (end.X - start.X) * (end.X - start.X) + (end.Y - start.Y) * (end.Y - start.Y);
                }

                var incoming = _changes.Values.Where(t => t.AddTo != null).GroupBy(t => t.AddTo)
                    .ToDictionary(g => g.Key, g => g.Count());
                var pending = new Queue<GH_Group>(_changes.Values.SelectMany(t => t.RemoveFrom).Distinct());
                while (pending.Count > 0)
                {
                    var group = pending.Dequeue();
                    if (incoming.TryGetValue(group, out var count) && count > 0) continue;
                    var visible = group.ObjectIDs.Where(id => _live.ContainsKey(id)
                        || (_objects.TryGetValue(id, out var obj) && IsManagedObject(obj))).ToList();
                    if (visible.Count == 0 || visible.Any(id => !_changes.TryGetValue(id, out var t)
                        || !t.RemoveFrom.Contains(group))) continue;

                    var keep = _changes[visible.OrderBy(Displacement).First()];
                    keep.RemoveFrom.Remove(group);
                    // Cancelling the transfer can remove another group's only arrival.
                    if (keep.AddTo != null && --incoming[keep.AddTo] == 0) pending.Enqueue(keep.AddTo);
                    keep.AddTo = null;
                }
            }

            public IEnumerable<GH_Group> AffectedGroups()
            {
                foreach (var transfer in _changes.Values)
                {
                    foreach (var group in transfer.RemoveFrom) yield return group;
                    if (transfer.AddTo != null) yield return transfer.AddTo;
                }
            }

            public int Apply(Action<string> log)
            {
                var count = 0;
                // Install replacements before releasing old links. Even a group
                // that exchanges its entire contents never has an empty outline.
                foreach (var change in _changes)
                {
                    var target = change.Value.AddTo;
                    if (target == null) continue;
                    target.AddObject(change.Key);
                    target.ExpireCaches();
                    count++;
                    log($"Added {ObjectLabel(_objects[change.Key])} to group {target.InstanceGuid}.");
                }
                foreach (var change in _changes)
                {
                    var id = change.Key;
                    foreach (var group in change.Value.RemoveFrom)
                    {
                        group.RemoveObject(id);
                        group.ExpireCaches();
                        count++;
                        log($"Removed {ObjectLabel(_objects[id])} from group {group.InstanceGuid}.");
                    }
                }
                return count;
            }
        }
    }
}
