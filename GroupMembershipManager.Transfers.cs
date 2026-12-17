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
        // One drop, placement or Refresh. Geometry and parent links are frozen until
        // all destinations, removals and undo snapshots have been determined.
        private sealed class MembershipPlan
        {
            private readonly Dictionary<Guid, IGH_DocumentObject> _objects;
            private readonly Dictionary<Guid, GroupRegion> _before;
            private readonly Dictionary<Guid, GroupRegion> _live;
            private readonly Dictionary<Guid, RectangleF> _exits;
            private readonly float _scale;
            private readonly SelectionContext _carried;
            private readonly SelectionContext _destinations;
            private readonly ILookup<Guid, GroupRegion> _parents;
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
                _parents = _before.Values.SelectMany(g => g.Group.ObjectIDs, (group, member) => new { group, member })
                    .ToLookup(link => link.member, link => link.group);
                _exits = new Dictionary<Guid, RectangleF>(exits);
                _scale = scale;
                _carried = carried;
                _destinations = destinations;

                // Extend the durable reference only with stationary leaves. Neither
                // a pending script move nor a dragged descendant may extend its own exit.
                if (moved.Count == 0) return;
                foreach (var group in _before.Values)
                {
                    if (destinations.IsCarriedGroup(group.Id)) continue;
                    var leaves = new HashSet<Guid>();
                    CollectLeafMembers(group.Group, objects, new HashSet<Guid>(), leaves);
                    if (!leaves.Overlaps(moved)) continue;
                    leaves.ExceptWith(moved);
                    if (leaves.Count == 0) continue;
                    var stationary = leaves.Select(id => objects[id].Attributes.Bounds).Aggregate(RectangleF.Union);
                    stationary.Inflate(GroupBoxPadding, GroupBoxPadding);
                    _exits[group.Id] = RectangleF.Union(Reference(group), stationary);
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

            public void PlaceComponent(IGH_DocumentObject obj, SelectionContext motion, HashSet<Guid> editedGroups)
            {
                // Refresh may descend into a manually edited child. A stationary
                // member cannot exit because of a stale baseline or a layout resize.
                if (editedGroups != null && _parents.Contains(obj.InstanceGuid))
                {
                    if (editedGroups.Count == 0) return;
                    var parents = _parents[obj.InstanceGuid].ToList();
                    if (parents.Any(g => IsAutoLocked(g.Group) || motion.IsCarriedGroup(g.Id))) return;
                    var center = GroupPlacementGeometry.Center(obj.Attributes.Bounds);
                    var child = FindInnermostGroup(_live.Values.Where(g => editedGroups.Contains(g.Id)
                        && !IsAutoLocked(g.Group) && g.Bounds.Contains(center)
                        && parents.All(parent => Ancestors(g.Id).Contains(parent.Id))), _objects);
                    if (child != null)
                    {
                        var transfer = new Transfer { AddTo = child.Group };
                        transfer.RemoveFrom.AddRange(parents.Select(g => g.Group));
                        _changes.Add(obj.InstanceGuid, transfer);
                    }
                    return;
                }
                Place(obj.InstanceGuid, obj.Attributes.Bounds, false, motion);
            }

            public void PlaceGroups()
            {
                foreach (var group in _live.Values.Where(g => _carried.IsCarriedGroup(g.Id)))
                {
                    // A native drag can leave a parent that was translated before mouse-down.
                    var motion = _destinations.IsCarriedGroup(group.Id) ? _destinations : _carried;
                    Place(group.Id, NestedFootprint(group), true, motion);
                }
            }

            private void Place(Guid id, RectangleF box, bool isGroup, SelectionContext motion)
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
                    else if (InExit(Reference(parent)) && InExit(parent.Bounds))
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
                        if ((Fits(parent.Bounds) && Fits(Reference(parent)))
                            || Ancestors(parent.Id).Contains(candidate)) return false;
                        // Outside the outline but still in its buffer: permit an
                        // intentional transfer to another branch of this hierarchy.
                        return Ancestors(parent.Id).Overlaps(Ancestors(candidate));
                    }

                    var hits = new List<GroupRegion>();
                    foreach (var group in _before.Values)
                    {
                        if (group.Id == id || IsAutoLocked(group.Group) || current.Contains(group)) continue;
                        var moving = _destinations.IsCarriedGroup(group.Id);
                        // A prior script move and a native drag are separate gestures.
                        // Never let two roots of the same gesture target one another.
                        var region = moving ? _live[group.Id] : group;
                        if (!Fits(region.Bounds)) continue;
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
                        var scope = FindInnermostGroup(Ancestors(id).Select(key => _before[key])
                            .Where(g => !current.Contains(g) && !IsAutoLocked(g.Group)
                                && !motion.IsCarriedGroup(g.Id) && Fits(g.Bounds)), _objects);
                        if (scope != null)
                            hits.RemoveAll(g => g.Id != scope.Id && !Ancestors(g.Id).Contains(scope.Id));
                    }
                    var target = FindInnermostGroup(hits, _objects);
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
