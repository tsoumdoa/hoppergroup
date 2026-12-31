using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Grasshopper;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Undo;
using Grasshopper.Kernel.Undo.Actions;
using Hopper.CanvasInput;

namespace HopperGroup
{
    internal sealed partial class GroupMembershipManager : IDisposable
    {
        private const float GroupBoxPadding = 10f;
        private const int MinimumGroupTapWindowMilliseconds = 650;
        // Grasshopper's undo record name for a canvas drag. Membership records merge
        // into it only when BOTH hold: the gesture added exactly one undo record, and
        // the latest record has exactly (ordinally) this name.
        private const string NativeDragUndoName = "Drag";
        // Nickname token that opts a group out of automatic membership changes. It is
        // matched case-insensitively anywhere in the nickname. It does not block
        // explicit GG additions.
        private const string AutoLockToken = "[lock]";
        internal const int DebugLogLineLimit = 200;
        private readonly Func<long> _shortcutTimestamp;
        private readonly Func<int> _doubleClickTime;
        private long? _firstGroupTapTimestamp;
        private bool _groupKeyDown;
        private volatile int _groupGestureVersion;
        private readonly List<GroupRegion> _groups = new List<GroupRegion>();
        private readonly Dictionary<Guid, PointF> _positionsAtMouseDown = new Dictionary<Guid, PointF>();
        private readonly Dictionary<Guid, RectangleF> _groupBoundsAtMouseDown = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, RectangleF> _blobFootprintsAtMouseDown = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, RectangleF> _settledGroupBounds = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, RectangleF> _exitBaselineBounds = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, HashSet<Guid>> _settledGroupMembers = new Dictionary<Guid, HashSet<Guid>>();
        private readonly Dictionary<Guid, PointF> _settledObjectPositions = new Dictionary<Guid, PointF>();
        private readonly Dictionary<Guid, HashSet<Guid>> _hiddenGroupMembers = new Dictionary<Guid, HashSet<Guid>>();
        private readonly HashSet<Guid> _reanchoredObjects = new HashSet<Guid>();
        private readonly HashSet<Guid> _newGroupIdsSinceSettled = new HashSet<Guid>();
        private readonly HashSet<Guid> _newObjectIdsSinceSettled = new HashSet<Guid>();
        // An outside drop is a placement decision too. A group can grow around
        // it during the same batch without that object ever entering the group.
        // Record the order of manual edits and placements independently of the
        // position snapshots, which are replaced after every unrelated drag.
        private readonly Dictionary<Guid, long> _acceptedPlacements = new Dictionary<Guid, long>();
        private readonly Dictionary<Guid, long> _pendingTargetEdits = new Dictionary<Guid, long>();
        private long _editVersion;
        private readonly Dictionary<Guid, long> _deletedPlacements = new Dictionary<Guid, long>();
        private readonly Dictionary<Guid, HashSet<Guid>> _observedTargets = new Dictionary<Guid, HashSet<Guid>>();
        private readonly HashSet<Guid> _addedObjectIds = new HashSet<Guid>();
        private readonly HashSet<Guid> _shortcutObjectIds = new HashSet<Guid>();
        private readonly Queue<string> _debugLog = new Queue<string>();
        private HopperGroupComponent _owner;
        private GH_Document _document;
        private GH_Canvas _canvas;
        private IDisposable _nativeShortcut;
        private GH_UndoRecord _pendingRemovalUndo;
        private bool _documentSubscribed;
        private readonly HashSet<string> _reportedErrors = new HashSet<string>();
        private bool _enabled;
        private bool _debug;
        private bool _handlingDrop;
        // Undo callbacks can replace objects between planning and applying a drop.
        private int _documentGeneration;
        // Reuse one first-instance index within a callback. Nested document
        // notifications invalidate it before any re-entrant processing.
        private Dictionary<Guid, IGH_DocumentObject> _eventIndex;
        private readonly Dictionary<Guid, RectangleF> _cachedLeafBounds = new Dictionary<Guid, RectangleF>();
        private bool _hasMouseDownSnapshot;
        private bool _hasSettledLayout;
        private Point _mouseDownLocation;
        private PointF _mouseDownCanvasPoint;
        private int _undoCountAtMouseDown;
        private float _exitScale = GroupPlacementGeometry.DefaultExitScale;

        public string Status { get; private set; } = "Ready";
        private string ActiveStatus => $"Active · {_groups.Count} group{(_groups.Count == 1 ? "" : "s")}";
        public int GroupCount => _groups.Count;
        public int LastChangeCount { get; private set; }
        public string DebugLog => _debugLog.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, _debugLog) + Environment.NewLine;
        public string ShortcutPrompt => _shortcutObjectIds.Count > 0
            ? $"Add {_shortcutObjectIds.Count} object(s)\nClick group; Esc cancels"
            : string.Empty;
        private string PendingShortcutStatus =>
            $"GG: click inside a destination group for {_shortcutObjectIds.Count} object(s); Esc cancels";

        internal GroupMembershipManager(Func<long> shortcutTimestamp = null, Func<int> doubleClickTime = null)
        {
            _shortcutTimestamp = shortcutTimestamp ?? Stopwatch.GetTimestamp;
            _doubleClickTime = doubleClickTime ?? (() => SystemInformation.DoubleClickTime);
        }

        public void Configure(HopperGroupComponent owner, GH_Document document, bool enabled, float exitScale, bool debug) =>
            Guard("Configure", () => ConfigureCore(owner, document, enabled, exitScale, debug));

        private void ConfigureCore(HopperGroupComponent owner, GH_Document document, bool enabled, float exitScale, bool debug)
        {
            var wasEnabled = _enabled;
            var documentChanged = _document != document;
            // Enabled/Locked changes after this call reach the manager only through the
            // owning component (OnComponentChanged -> DocumentSessionRegistry), so an
            // owner must be registered there. The Locked check below covers the state
            // at configuration time for any caller.
            _owner = owner;
            _enabled = enabled && document != null && (_owner == null || !_owner.Locked);
            _exitScale = GroupPlacementGeometry.NormalizeExitScale(exitScale);
            _debug = debug;

            if (documentChanged)
            {
                UnsubscribeDocument();
                ClearDragState();
                CancelShortcut();
                ClearSettledLayout();
                _eventIndex = null;
                _document = document;
            }

            if (_enabled)
            {
                if (!wasEnabled || documentChanged)
                {
                    SubscribeDocument();
                }
                WireCanvas();
                if (!wasEnabled || documentChanged)
                {
                    RebuildGroupCache();
                }
                if (!_hasSettledLayout)
                {
                    RememberSettledLayout();
                }
                if (!wasEnabled || documentChanged)
                {
                    Status = ActiveStatus;
                }
            }
            else
            {
                UnsubscribeDocument();
                UnwireCanvas();
                ClearDragState();
                ClearSettledLayout();
                _groups.Clear();
                LastChangeCount = 0;
                Status = "Off";
            }
            Guard("UpdateShortcutPrompt", () => _owner?.UpdateShortcutPrompt());
        }

        // GH_Document.Read calls AddedToDocument while it is still inserting
        // objects, without ObjectsAdded events. Open sees the complete file.
        internal void CaptureOpenedLayout()
        {
            if (!_enabled || _document == null) return;
            ClearSettledLayout();
            RebuildGroupCache();
            RememberSettledLayout();
        }

        public void RefreshAllObjects() =>
            Guard("RefreshAllObjects", () => RefreshAllObjectsCore());

        private void RefreshAllObjectsCore()
        {
            if (!_enabled || _document == null)
            {
                LastChangeCount = 0;
                Status = _enabled ? "No document" : "Off";
                return;
            }

            // A stationary member already has an accepted home. A new outline (e.g.
            // after resizing a panel) is not a second drag. Pending moves are merged
            // into this list by ProcessObjects, including moves of grouped members.
            ProcessObjects(GetManagedObjects(), refreshCache: true, expireOwner: false,
                selectionContext: SelectionContext.Empty, reconcileExternalMoves: true, refreshAll: true);
        }

        public void Dispose() =>
            Guard("Dispose", () => DisposeCore());

        private void DisposeCore()
        {
            _enabled = false;
            try
            {
                UnwireCanvas();
            }
            finally
            {
                UnsubscribeDocument();
                _groups.Clear();
                ClearDragState();
                ClearSettledLayout();
                _owner = null;
                _document = null;
            }
        }

        private void SubscribeDocument()
        {
            if (_document == null || _documentSubscribed)
            {
                return;
            }

            _documentSubscribed = true;
            _document.ObjectsAdded += OnObjectsAdded;
            _document.ObjectsDeleted += OnObjectsDeleted;
            _document.UndoStateChanged += OnUndoStateChanged;
        }

        private void UnsubscribeDocument()
        {
            _pendingRemovalUndo = null;
            if (_document == null || !_documentSubscribed)
            {
                return;
            }

            _documentSubscribed = false;
            _document.ObjectsAdded -= OnObjectsAdded;
            _document.ObjectsDeleted -= OnObjectsDeleted;
            _document.UndoStateChanged -= OnUndoStateChanged;
        }

        private void OnUndoStateChanged(object sender, GH_DocUndoEventArgs e) =>
            Guard("OnUndoStateChanged", () => OnUndoStateChangedCore(sender, e));

        private void OnUndoStateChangedCore(object sender, GH_DocUndoEventArgs e)
        {
            if (!_enabled || _handlingDrop)
            {
                return;
            }

            if (e.Operation == GH_UndoOperation.ClearUndoStack)
            {
                _pendingRemovalUndo = null;
                _deletedPlacements.Clear();
            }
            if (e.Operation == GH_UndoOperation.RecordAdded)
            {
                _pendingRemovalUndo = e.Record != null && e.Record.Actions.Any(action => action is GH_RemoveObjectAction)
                    ? e.Record : null;
                if (RecordsAppliedLayout(e.Record)) AcceptAppliedLayout(e.Record);
                return;
            }
            if (e.Operation != GH_UndoOperation.Undo && e.Operation != GH_UndoOperation.Redo)
            {
                return;
            }

            _pendingRemovalUndo = null;
            // ObjectsAdded also fires for a paste. Only reinstate a deleted
            // placement when the host confirms it has just replayed history.
            foreach (var id in _addedObjectIds)
            {
                if (!_deletedPlacements.TryGetValue(id, out var placedAt)) continue;
                _acceptedPlacements[id] = placedAt;
                _deletedPlacements.Remove(id);
            }
            foreach (var id in _newGroupIdsSinceSettled)
            {
                if (!_deletedPlacements.TryGetValue(id, out var edit)) continue;
                _deletedPlacements.Remove(id);
                if (edit == 0) _pendingTargetEdits.Remove(id);
                else _pendingTargetEdits[id] = edit;
            }
            ClearDragState();
            CancelShortcut();
            RebuildGroupCache();
            // Respect restored links (including exits) without marking every
            // stationary member as having seen all pending manual edits.
            foreach (var group in _groups)
            {
                if (!_settledGroupMembers.TryGetValue(group.Id, out var previous)) continue;
                if (_observedTargets.TryGetValue(group.Id, out var observed)
                    && !observed.SetEquals(group.Group.ObjectIDs))
                    _pendingTargetEdits.Remove(group.Id);
                var changed = new HashSet<Guid>(previous);
                changed.SymmetricExceptWith(group.Group.ObjectIDs);
                foreach (var id in changed)
                    if (_settledObjectPositions.ContainsKey(id)) _acceptedPlacements[id] = _editVersion;
            }
            RememberSettledLayout();
            LastChangeCount = 0;
            Status = ActiveStatus;
            _owner?.ScheduleOutputRefresh();
        }

        // A layout command (such as HopperFormat) moves objects and then records only
        // their previous layout. Grasshopper's Drag and Split record during a canvas
        // interaction. Its nudge (Alt+arrow) and Align (a mouse press) record before
        // moving, but an earlier nudge can already be pending at that point.
        private bool RecordsAppliedLayout(GH_UndoRecord record) =>
            record != null && record.Actions.Count > 0
            && record.Actions.All(action => action is GH_PivotAction || action is GH_LayoutAction)
            && Control.ModifierKeys != Keys.Alt && Control.MouseButtons == MouseButtons.None
            && _canvas?.IsActiveInteraction != true;

        // Older layout records do not expose object IDs. Keep accepting the whole
        // layout for those, but narrow Format's snapshot when it publishes IDs.
        private void AcceptAppliedLayout(GH_UndoRecord record)
        {
            var resizes = record.Actions.Any(action => action is GH_LayoutAction);
            // An object without a settled position had no usable bounds until now.
            // A panel can be resized, moving its center, without moving its pivot. Other
            // size changes, such as a longer label, are not this command's work.
            var changed = GetManagedObjects().Where(obj =>
                !_settledObjectPositions.TryGetValue(obj.InstanceGuid, out var settled)
                || settled != GetMovementPosition(obj)
                || (resizes && _cachedLeafBounds.TryGetValue(obj.InstanceGuid, out var bounds)
                    && bounds.Size != obj.Attributes.Bounds.Size)).ToList();
            HashSet<Guid> scope = null;
            if (record.GetType().FullName == "HopperFormat.FormatUndoRecord"
                && record.GetType().GetProperty("HopperLayoutObjectIds")?.GetValue(record) is Guid[] ids)
            {
                scope = new HashSet<Guid>(ids);
                changed.RemoveAll(obj => !scope.Contains(obj.InstanceGuid));
            }
            // A script can also record before it moves anything. Keep the exit boundaries
            // then. A first measurement alone does not show that a layout was applied.
            if (!changed.Any(obj => _settledObjectPositions.ContainsKey(obj.InstanceGuid))) return;
            // Keep earlier manual edits available to the next Refresh. They apply to
            // unchanged objects only: the layout placed the others afterwards.
            CaptureAllTargetEdits();
            foreach (var obj in changed.Where(IsPlaceable)) _acceptedPlacements[obj.InstanceGuid] = _editVersion;
            if (scope == null) RebuildGroupCache();
            else
            {
                // Compute outlines as if only the formatted objects moved. A live
                // group outline would already include any pending member exits.
                foreach (var obj in changed)
                {
                    _settledObjectPositions[obj.InstanceGuid] = GetMovementPosition(obj);
                    _reanchoredObjects.Add(obj.InstanceGuid);
                }
                RestoreSettledGroupCache(SelectionContext.Empty, null);
            }
            RememberSettledLayout(scope: scope);
        }

        private void WireCanvas()
        {
            var activeCanvas = Instances.ActiveCanvas;
            if (activeCanvas == null || ReferenceEquals(activeCanvas, _canvas))
            {
                return;
            }

            UnwireCanvas();
            _canvas = activeCanvas;
            _canvas.MouseDown += OnCanvasMouseDown;
            _canvas.MouseUp += OnCanvasMouseUp;
            _canvas.KeyDown += OnCanvasKeyDown;
            _canvas.KeyUp += OnCanvasKeyUp;
            _canvas.LostFocus += OnCanvasLostFocus;
            _canvas.DocumentChanged += OnCanvasDocumentChanged;
            _canvas.MouseWheel += OnCanvasMouseWheel;
            _nativeShortcut = CanvasShortcutHook.Attach(_canvas, Keys.G, CanCaptureShortcut,
                DispatchNativeShortcut, () => Guard("ShortcutReset", ResetGroupTaps));
            if (_nativeShortcut != null) ObserveHostEscape(true);
            Log("Subscribed to active Grasshopper canvas mouse events.");
        }

        private void UnwireCanvas()
        {
            CancelShortcut();
            var shortcut = _nativeShortcut;
            _nativeShortcut = null;
            try
            {
                if (shortcut != null) ObserveHostEscape(false);
                shortcut?.Dispose();
            }
            finally
            {
                if (_canvas != null)
                {
                    _canvas.MouseDown -= OnCanvasMouseDown;
                    _canvas.MouseUp -= OnCanvasMouseUp;
                    _canvas.KeyDown -= OnCanvasKeyDown;
                    _canvas.KeyUp -= OnCanvasKeyUp;
                    _canvas.LostFocus -= OnCanvasLostFocus;
                    _canvas.DocumentChanged -= OnCanvasDocumentChanged;
                    _canvas.MouseWheel -= OnCanvasMouseWheel;
                    _canvas = null;
                }
                ClearDragState();
            }
        }

        private void OnObjectsAdded(object sender, GH_DocObjectEventArgs e) =>
            Guard("OnObjectsAdded", () => OnObjectsAddedCore(sender, e));

        private void OnObjectsAddedCore(object sender, GH_DocObjectEventArgs e)
        {
            _eventIndex = null;
            _documentGeneration++;
            if (!_enabled)
            {
                return;
            }

            // A group pasted with loose objects is part of their starting layout.
            OnObjectsChanged(e);
            // Timestamp earlier manual edits before accepting this insertion.
            if (!_handlingDrop && _hasSettledLayout)
            {
                if (e.Objects.Any(o => o != null && o.ComponentGuid != AnnotationId))
                    CaptureTargetEdits();
                foreach (var group in e.Objects.OfType<GH_Group>())
                {
                    if (!DocumentIndex().TryGetValue(group.InstanceGuid, out var firstGroup)
                        || !ReferenceEquals(firstGroup, group)) continue;
                    _newGroupIdsSinceSettled.Add(group.InstanceGuid);
                    // A pasted group may not have a visible outline until first paint.
                    ObserveTarget(group, _editVersion + 1);
                    // Ctrl+G explicitly places the selected objects in this parent,
                    // even if one of its children also has a pending edit.
                    foreach (var member in group.ObjectIDs)
                        if (_settledObjectPositions.ContainsKey(member))
                            _acceptedPlacements[member] = _editVersion;
                }
            }
            // A single insertion needs just one lookup, without allocating a
            // full index. Batch additions share one quiet index.
            var objectsById = e.Objects.Skip(1).Any() ? DocumentIndex(logDuplicates: false) : _eventIndex;
            foreach (var obj in e.Objects.Where(obj => obj != null && !(obj is GH_Group)))
            {
                // Keep only the first document object with this id (by reference).
                IGH_DocumentObject first;
                if (objectsById == null)
                    first = _document.Objects.FirstOrDefault(item => item?.InstanceGuid == obj.InstanceGuid);
                else
                    objectsById.TryGetValue(obj.InstanceGuid, out first);
                if (!ReferenceEquals(first, obj))
                {
                    Log($"Duplicate object id {obj.InstanceGuid}; keeping the first object.");
                    continue;
                }
                _addedObjectIds.Add(obj.InstanceGuid);
                // Creation accepts the existing links, including no group at all.
                // A later drag can enter a group even if it starts inside it.
                if (obj.ComponentGuid != AnnotationId) _acceptedPlacements[obj.InstanceGuid] = _editVersion;
                if (_hasSettledLayout && IsManagedObject(obj))
                {
                    _settledObjectPositions[obj.InstanceGuid] = GetMovementPosition(obj);
                    _newObjectIdsSinceSettled.Add(obj.InstanceGuid);
                }
            }
        }

        private void OnObjectsDeleted(object sender, GH_DocObjectEventArgs e) =>
            Guard("OnObjectsDeleted", () => OnObjectsDeletedCore(sender, e));

        private void OnObjectsDeletedCore(object sender, GH_DocObjectEventArgs e)
        {
            _eventIndex = null;
            _documentGeneration++;
            if (!_enabled)
            {
                return;
            }

            var removalUndo = _pendingRemovalUndo;
            _pendingRemovalUndo = null;
            var changes = PromoteDeletedGroupContents(e.Objects.OfType<GH_Group>(), removalUndo);
            var selectionChanged = false;
            foreach (var obj in e.Objects)
            {
                _addedObjectIds.Remove(obj.InstanceGuid);
                _positionsAtMouseDown.Remove(obj.InstanceGuid);
                _settledObjectPositions.Remove(obj.InstanceGuid);
                _reanchoredObjects.Remove(obj.InstanceGuid);
                _newObjectIdsSinceSettled.Remove(obj.InstanceGuid);
                if (_acceptedPlacements.TryGetValue(obj.InstanceGuid, out var placedAt))
                {
                    _deletedPlacements[obj.InstanceGuid] = placedAt;
                    _acceptedPlacements.Remove(obj.InstanceGuid);
                }
                if (obj is GH_Group)
                {
                    _newGroupIdsSinceSettled.Remove(obj.InstanceGuid);
                    _pendingTargetEdits.TryGetValue(obj.InstanceGuid, out var edit);
                    _deletedPlacements[obj.InstanceGuid] = edit;
                }
                _observedTargets.Remove(obj.InstanceGuid);
                _pendingTargetEdits.Remove(obj.InstanceGuid);
                selectionChanged |= _shortcutObjectIds.Remove(obj.InstanceGuid);
                _settledGroupBounds.Remove(obj.InstanceGuid);
                _exitBaselineBounds.Remove(obj.InstanceGuid);
                _settledGroupMembers.Remove(obj.InstanceGuid);
            }

            OnObjectsChanged(e);
            if (changes > 0)
            {
                LastChangeCount = changes;
                _document.IsModified = true;
                Status = _shortcutObjectIds.Count > 0 ? PendingShortcutStatus
                    : $"Last: {changes} membership updates";
                Instances.InvalidateCanvas();
            }
            if (selectionChanged)
            {
                if (_shortcutObjectIds.Count == 0)
                {
                    CancelShortcut("Add to group cancelled: selected objects deleted");
                }
                else
                {
                    ResetGroupTaps();
                    Status = PendingShortcutStatus;
                }
                _owner?.ScheduleOutputRefresh();
            }
        }

        private int PromoteDeletedGroupContents(IEnumerable<GH_Group> deletedGroups, GH_UndoRecord removalUndo)
        {
            var deletedById = BuildObjectIndex(deletedGroups);
            if (deletedById.Count == 0)
            {
                return 0;
            }

            var objectsById = DocumentIndex();
            var changes = 0;
            foreach (var parent in objectsById.Values.OfType<GH_Group>())
            {
                if (IsAutoLocked(parent)) continue;
                // Use real membership links, including parents left without visible bounds.
                // Geometric containment cannot identify the original parent after deletion.
                var removedChildren = parent.ObjectIDs.Where(deletedById.ContainsKey).ToList();
                if (removedChildren.Count == 0) continue;
                var survivors = new HashSet<Guid>();
                var visited = new HashSet<Guid>();
                foreach (var childId in removedChildren)
                {
                    CollectSurvivingGroupContents(deletedById[childId], deletedById, objectsById, visited, survivors);
                }
                survivors.RemoveWhere(id => id == parent.InstanceGuid || parent.ObjectIDs.Contains(id)
                    || (objectsById[id] is GH_Group child
                        && GroupContainsDescendant(child, parent.InstanceGuid, objectsById)));

                // Native Ungroup/Delete already has an undo record. Restore parents
                // after recreating deleted groups on Undo, and before deleting them on
                // Redo. This also prevents replayed deletion from promoting them again.
                if (removalUndo != null && _document.UndoServer.UndoGuids.FirstOrDefault() == removalUndo.Guid)
                {
                    removalUndo.Actions.Insert(0, new MembershipAction(parent));
                }
                foreach (var childId in removedChildren) parent.RemoveObject(childId);
                foreach (var id in survivors)
                {
                    parent.AddObject(id);
                    changes++;
                    Log($"Promoted {id} to parent group {parent.InstanceGuid} after group deletion.");
                }
                parent.ExpireCaches();
            }

            return changes;
        }

        private static void CollectSurvivingGroupContents(GH_Group group,
            Dictionary<Guid, GH_Group> deletedById, Dictionary<Guid, IGH_DocumentObject> objectsById,
            HashSet<Guid> visited, HashSet<Guid> survivors)
        {
            if (!visited.Add(group.InstanceGuid)) return;
            foreach (var id in group.ObjectIDs)
            {
                if (deletedById.TryGetValue(id, out var deletedChild))
                {
                    CollectSurvivingGroupContents(deletedChild, deletedById, objectsById, visited, survivors);
                }
                else if (objectsById.ContainsKey(id))
                {
                    // Keep surviving groups as groups instead of flattening their descendants.
                    survivors.Add(id);
                }
            }
        }

        private void OnObjectsChanged(GH_DocObjectEventArgs e)
        {
            if (e.Objects.Any(obj => obj is GH_Group))
            {
                Log("Group object added or deleted; rebuilding cache.");

                if (_enabled)
                {
                    RebuildGroupCache();
                    SyncSettledGroups();
                    Status = _shortcutObjectIds.Count > 0
                        ? PendingShortcutStatus
                        : ActiveStatus;
                    _owner?.ScheduleOutputRefresh();
                }
            }
        }

        private void OnCanvasMouseDown(object sender, MouseEventArgs e) =>
            Guard("OnCanvasMouseDown", () => OnCanvasMouseDownCore(sender, e));

        private void OnCanvasMouseDownCore(object sender, MouseEventArgs e)
        {
            ResetGroupTaps();
            if (!_enabled || _handlingDrop || e.Button != MouseButtons.Left || !IsCurrentCanvasDocument())
            {
                return;
            }

            _positionsAtMouseDown.Clear();
            var unchanged = _hasSettledLayout;
            int groupCount = 0;
            foreach (var obj in DocumentIndex().Values)
            {
                if (obj is GH_Group group)
                {
                    if (_hiddenGroupMembers.TryGetValue(group.InstanceGuid, out var hidden))
                    {
                        if (!hidden.SetEquals(group.ObjectIDs)) unchanged = false;
                    }
                    else groupCount++;
                    continue;
                }
                if (!IsManagedObject(obj)) continue;
                if (unchanged && (!_cachedLeafBounds.TryGetValue(obj.InstanceGuid, out var bounds)
                    || bounds != obj.Attributes.Bounds)) unchanged = false;
                // Component bounds can resize during layout without translating the
                // object. Use its movement anchor separately from containment geometry.
                _positionsAtMouseDown[obj.InstanceGuid] = GetMovementPosition(obj);
            }

            // Preserve the drag-start outline, including silent edits made by
            // scripts. Stationary clicks need no global cache invalidation.
            if (!unchanged || _positionsAtMouseDown.Count != _cachedLeafBounds.Count
                || groupCount != _groups.Count || _groups.Any(region =>
                    region.Nickname != region.Group.NickName || region.Border != region.Group.Border
                    || region.CachedMembers == null || !region.CachedMembers.SetEquals(region.Group.ObjectIDs)
                    || region.Bounds != region.Group.Attributes?.Bounds))
            {
                RebuildGroupCache();
                // Keep outline inputs separate from movement history: a click
                // can update geometry without accepting a pending external move.
                _cachedLeafBounds.Clear();
                var index = DocumentIndex();
                foreach (var id in _positionsAtMouseDown.Keys)
                    _cachedLeafBounds[id] = index[id].Attributes.Bounds;
                foreach (var region in _groups)
                    region.CachedMembers = new HashSet<Guid>(region.Group.ObjectIDs);
            }

            _groupBoundsAtMouseDown.Clear();
            _blobFootprintsAtMouseDown.Clear();
            foreach (var group in _groups)
            {
                _groupBoundsAtMouseDown[group.Id] = group.Bounds;
                if (group.Group.Border == GH_GroupBorder.Blob)
                    _blobFootprintsAtMouseDown[group.Id] = NestedFootprint(group);
            }

            _hasMouseDownSnapshot = true;
            _mouseDownLocation = e.Location;
            _mouseDownCanvasPoint = _canvas.Viewport.UnprojectPoint(e.Location);
            _undoCountAtMouseDown = _document.UndoServer.UndoCount;
            Log("Frozen group cache at drag start.");
        }

        private void OnCanvasMouseUp(object sender, MouseEventArgs e) =>
            Guard("OnCanvasMouseUp", () => OnCanvasMouseUpCore(sender, e));

        private void OnCanvasMouseUpCore(object sender, MouseEventArgs e)
        {
            if (!_enabled || _handlingDrop || e.Button != MouseButtons.Left || !IsCurrentCanvasDocument())
            {
                return;
            }

            if (_shortcutObjectIds.Count > 0)
            {
                var point = _canvas.Viewport.UnprojectPoint(e.Location);
                // Explicit clicks include [lock] groups, independent of what GH
                // selected (a component, the outline, or nothing at all).
                var objectsById = DocumentIndex();
                var candidates = objectsById.Values.OfType<GH_Group>()
                    .Where(group => !_shortcutObjectIds.Contains(group.InstanceGuid));
                var target = FindShortcutTarget(candidates, point, objectsById);
                if (target != null && _hasMouseDownSnapshot
                    && Math.Abs(e.Location.X - _mouseDownLocation.X) <= 3
                    && Math.Abs(e.Location.Y - _mouseDownLocation.Y) <= 3
                    && GetManagedObjects().All(obj =>
                        _positionsAtMouseDown.TryGetValue(obj.InstanceGuid, out var position)
                        && position == GetMovementPosition(obj)))
                {
                    AddShortcutSelection(target.Group);
                    ClearDragState();
                    return;
                }
                CancelShortcut(target == null ? "Add to group cancelled: no group under cursor"
                    : "Add to group cancelled: destination click became a drag");
                _owner?.ScheduleOutputRefresh();
            }

            // Auto-pan may move the canvas beneath a stationary pointer.
            if (!_hasMouseDownSnapshot || (e.Location == _mouseDownLocation
                && _canvas.Viewport.UnprojectPoint(e.Location) == _mouseDownCanvasPoint))
            {
                ClearDragState();
                return;
            }

            var selection = _document.SelectedObjects();
            var selectedIds = new HashSet<Guid>(selection.Select(obj => obj.InstanceGuid));
            var managedObjects = GetManagedObjects();
            var movedObjects = managedObjects
                .Where(obj => _positionsAtMouseDown.TryGetValue(obj.InstanceGuid, out var previous)
                    && previous != GetMovementPosition(obj))
                .ToList();
            var selectedGroups = new HashSet<Guid>(selection.OfType<GH_Group>().Select(group => group.InstanceGuid));
            var groupMoved = selectedGroups.Count > 0 && movedObjects.Count == 0
                && _groups.Any(group => selectedGroups.Contains(group.Id)
                    && _groupBoundsAtMouseDown.TryGetValue(group.Id, out var previous)
                    && GetCurrentGroupBounds(group.Group) != previous);
            var selectionContext = CreateSelectionContext(movedObjects, selectedIds, selectedGroups);
            // Drawing or adjusting an annotation must not commit unrelated moves
            // into HopperDraw's undo step. Whole groups still move as a unit.
            if (!groupMoved && !selectionContext.HasCarriedGroups && !movedObjects.Any(IsPlaceable))
            {
                // The next drag must count these annotations as stationary content
                // at their new anchors, without settling any pending component moves.
                foreach (var annotation in movedObjects)
                {
                    _settledObjectPositions[annotation.InstanceGuid] = GetMovementPosition(annotation);
                    _reanchoredObjects.Add(annotation.InstanceGuid);
                }
                ClearDragState();
                return;
            }

            var movedIds = new HashSet<Guid>(movedObjects.Select(obj => obj.InstanceGuid));
            var nativeDragWasRecorded = _document.UndoServer.UndoCount == _undoCountAtMouseDown + 1
                && _document.UndoServer.UndoNames.FirstOrDefault() == NativeDragUndoName;
            var pendingExternalIds = new HashSet<Guid>(ExternalMoveCandidates(managedObjects)
                .Where(obj => _settledObjectPositions.TryGetValue(obj.InstanceGuid, out var settled)
                    && settled != (_positionsAtMouseDown.TryGetValue(obj.InstanceGuid, out var atMouseDown)
                        ? atMouseDown
                        : GetMovementPosition(obj)))
                .Select(obj => obj.InstanceGuid));
            var externalSnapshot = pendingExternalIds.Count > 0
                ? new MovementSnapshot(_positionsAtMouseDown, _groupBoundsAtMouseDown, _blobFootprintsAtMouseDown)
                : null;
            ClearDragState();

            ProcessObjects(movedObjects, refreshCache: groupMoved, expireOwner: true,
                selectionContext: selectionContext, mergeWithNativeDrag: nativeDragWasRecorded,
                reconcileExternalMoves: pendingExternalIds.Count > 0, externalObjectIds: pendingExternalIds,
                externalSnapshot: externalSnapshot, gestureMovedIds: movedIds);
        }

        private void OnCanvasKeyDown(object sender, KeyEventArgs e) =>
            Guard("OnCanvasKeyDown", () => OnCanvasKeyDownCore(sender, e));

        private void OnCanvasKeyDownCore(object sender, KeyEventArgs e)
        {
            if (_nativeShortcut != null && e.KeyCode != Keys.Escape) return;
            HandleShortcutKeyDown(e);
        }

        partial void ObserveHostEscape(bool subscribe);
        partial void PeerClaimedEscape();

        private bool CanCaptureShortcut(Keys key)
        {
            var eligible = false;
            Guard("CanCaptureShortcut", () => eligible = CanCaptureShortcutCore(key));
            return eligible;
        }

        private bool CanCaptureShortcutCore(Keys key)
        {
            if (!_enabled || !IsCurrentCanvasDocument() || _handlingDrop
                || (_owner != null && _owner.Locked) || !_canvas.ModifiersEnabled
                || _canvas.IsActiveInteraction || _canvas.IsActiveWidget || _canvas.IsActiveObject)
                return false;
            if (GH_Canvas.NavigationPanLeft == Keys.G || GH_Canvas.NavigationPanRight == Keys.G
                || GH_Canvas.NavigationPanUp == Keys.G || GH_Canvas.NavigationPanDown == Keys.G
                || GH_Canvas.NavigationZoomIn == Keys.G || GH_Canvas.NavigationZoomOut == Keys.G
                || CanvasShortcutHook.HasReservedShortcut(_canvas, Keys.G)) return false;
            return key == Keys.G && (_shortcutObjectIds.Count > 0
                || _document.SelectedObjects().Any(obj => obj != null && obj != _owner));
        }

        private void DispatchNativeShortcut(Keys key, bool down) =>
            Guard("DispatchNativeShortcut", () => DispatchNativeShortcutCore(key, down));

        private void DispatchNativeShortcutCore(Keys key, bool down)
        {
            var args = new KeyEventArgs(key);
            if (down) HandleShortcutKeyDown(args);
            else OnCanvasKeyUp(_canvas, args);
        }

        private void HandleShortcutKeyDown(KeyEventArgs e)
        {
            if (!_enabled || !IsCurrentCanvasDocument() || !_canvas.Focused
                || e.Modifiers != Keys.None)
            {
                ResetGroupTaps();
                return;
            }

            if (e.Handled)
            {
                if (e.KeyCode == Keys.Escape && _shortcutObjectIds.Count > 0) PeerClaimedEscape();
                ResetGroupTaps();
                return;
            }
            if (e.KeyCode == Keys.Escape && _shortcutObjectIds.Count > 0)
            {
                CancelShortcut("Add to group cancelled");
                _owner?.ScheduleOutputRefresh();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode != Keys.G)
            {
                ResetGroupTaps();
                return;
            }

            var selected = _document.SelectedObjects();
            if (_shortcutObjectIds.Count == 0 && !selected.Any(obj => obj != null && obj != _owner))
            {
                ResetGroupTaps();
                return;
            }

            // Consume both G presses on the canvas, but require two distinct taps:
            // keyboard auto-repeat must never activate the command.
            // Do not replay a lone G later: RhinoApp.SendKeystrokes writes to the
            // current Rhino command line, not the original GH input context. Focus,
            // command state and key ordering may have changed during the tap window.
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (_groupKeyDown) return;
            _groupKeyDown = true;
            _groupGestureVersion++;
            var timestamp = _shortcutTimestamp();
            if (!_firstGroupTapTimestamp.HasValue
                || (timestamp - _firstGroupTapTimestamp.Value) * 1000.0 / Stopwatch.Frequency
                    > Math.Max(MinimumGroupTapWindowMilliseconds, _doubleClickTime()))
            {
                _firstGroupTapTimestamp = timestamp;
                return;
            }
            _firstGroupTapTimestamp = null;

            var groups = selected.OfType<GH_Group>().ToList();
            var nonGroups = selected.Where(obj => obj != null && obj != _owner && !(obj is GH_Group)).ToList();
            if (groups.Count == 1 && nonGroups.Count > 0)
            {
                // A single selected group supplies an explicit destination. Use
                // exactly the same additive membership/undo path as a GG click.
                _shortcutObjectIds.Clear();
                foreach (var obj in nonGroups) _shortcutObjectIds.Add(obj.InstanceGuid);
                AddShortcutSelection(groups[0]);
            }
            else if (groups.Count == 1 && _shortcutObjectIds.Count > 0)
            {
                AddShortcutSelection(groups[0]);
            }
            else if (groups.Count > 1 && FindHoveredGroup(groups) is GH_Group hovered)
            {
                // Several selected groups are ambiguous; the one under the cursor
                // at the second tap is the destination for everything else.
                _shortcutObjectIds.Clear();
                foreach (var obj in selected.Where(obj => obj != null && obj != _owner && obj != hovered))
                {
                    _shortcutObjectIds.Add(obj.InstanceGuid);
                }
                AddShortcutSelection(hovered);
            }
            else
            {
                _shortcutObjectIds.Clear();
                foreach (var obj in selected.Where(obj => obj != null && obj != _owner))
                {
                    _shortcutObjectIds.Add(obj.InstanceGuid);
                }
                Status = _shortcutObjectIds.Count == 0
                    ? "Select objects before tapping G twice"
                    : PendingShortcutStatus;
                _owner?.ScheduleOutputRefresh();
            }
        }

        private GH_Group FindHoveredGroup(IEnumerable<GH_Group> candidates)
        {
            var client = _canvas.PointToClient(Control.MousePosition);
            if (!_canvas.ClientRectangle.Contains(client)) return null;
            return FindShortcutTarget(candidates, _canvas.Viewport.UnprojectPoint(client),
                DocumentIndex())?.Group;
        }

        // Explicit shortcuts choose the smallest hit region, including locked groups.
        private static GroupRegion FindShortcutTarget(IEnumerable<GH_Group> candidates, PointF point,
            Dictionary<Guid, IGH_DocumentObject> objectsById)
        {
            // A candidate's outline can read an unselected child's cached outline.
            foreach (var group in objectsById.Values.OfType<GH_Group>()) group.ExpireCaches();
            return FindInnermostGroup(candidates
                .Select(group => TryCreateRegion(group, out var region, expireCaches: false) ? region : null)
                .Where(region => region != null && region.Bounds.Contains(point)),
                (group, other) => HasChildGroup(group, objectsById) && GroupContainsDescendant(group, other, objectsById));
        }

        private void OnCanvasKeyUp(object sender, KeyEventArgs e) =>
            Guard("OnCanvasKeyUp", () => OnCanvasKeyUpCore(sender, e));

        private void OnCanvasKeyUpCore(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.G) _groupKeyDown = false;
        }

        private void OnCanvasLostFocus(object sender, EventArgs e) =>
            Guard("OnCanvasLostFocus", () => OnCanvasLostFocusCore(sender, e));

        private void OnCanvasLostFocusCore(object sender, EventArgs e)
        {
            ClearDragState();
            var pending = _shortcutObjectIds.Count > 0;
            CancelShortcut(pending ? "Add to group cancelled: canvas lost focus" : null);
            if (pending) _owner?.ScheduleOutputRefresh();
        }

        private void OnCanvasMouseWheel(object sender, MouseEventArgs e) =>
            Guard("OnCanvasMouseWheel", ResetGroupTaps);

        private void OnCanvasDocumentChanged(object sender, GH_CanvasDocumentChangedEventArgs e) =>
            Guard("OnCanvasDocumentChanged", () => OnCanvasDocumentChangedCore(sender, e));

        private void OnCanvasDocumentChangedCore(object sender, GH_CanvasDocumentChangedEventArgs e)
        {
            ClearDragState();
            CancelShortcut(_shortcutObjectIds.Count > 0
                ? "Add to group cancelled: active document changed" : null);
            _owner?.ScheduleOutputRefresh();
        }

        private void ResetGroupTaps()
        {
            _firstGroupTapTimestamp = null;
            _groupKeyDown = false;
        }

        private void CancelShortcut(string status = null)
        {
            _shortcutObjectIds.Clear();
            ResetGroupTaps();
            if (status != null) Status = status;
            Guard("UpdateShortcutPrompt", () => _owner?.UpdateShortcutPrompt());
        }

        private void AddShortcutSelection(GH_Group target)
        {
            var objectsById = DocumentIndex();
            var recordedGroups = new HashSet<Guid>();
            var changes = 0;
            CaptureAllTargetEdits();
            var existing = new HashSet<Guid>(target.ObjectIDs);
            foreach (var id in _shortcutObjectIds)
            {
                if (!objectsById.TryGetValue(id, out var obj) || obj == target || obj == _owner
                    || (obj is GH_Group child && GroupContainsDescendant(child, target.InstanceGuid, objectsById))
                    || existing.Contains(id))
                {
                    continue;
                }
                RecordGroupUndo(target, recordedGroups);
                target.AddObject(id);
                if (IsPlaceable(obj)) _acceptedPlacements[id] = _editVersion;
                if (_newObjectIdsSinceSettled.Remove(id) && IsManagedObject(obj))
                    _settledObjectPositions[id] = GetMovementPosition(obj);
                changes++;
            }
            _shortcutObjectIds.Clear();
            if (changes > 0)
            {
                target.ExpireCaches();
                _document.IsModified = true;
                Instances.InvalidateCanvas();
                RebuildGroupCache();
                // Treat this like a manual membership edit. Other objects may have
                // pending external moves that still need their settled boundaries.
            }
            LastChangeCount = changes;
            Status = changes > 0 ? $"Last: +{changes} → '{GroupLabel(target)}'" : $"Already in '{GroupLabel(target)}'";
            _owner?.ScheduleOutputRefresh();
        }

        private static string GroupLabel(GH_Group group) =>
            string.IsNullOrWhiteSpace(group.NickName) ? "Group" : group.NickName;

        private static bool GroupContainsDescendant(GH_Group group, Guid id,
            Dictionary<Guid, IGH_DocumentObject> objectsById, Func<GH_Group, bool> holds = null)
        {
            var visited = new HashSet<Guid>();
            var pending = new Stack<GH_Group>();
            pending.Push(group);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (!visited.Add(current.InstanceGuid)) continue;
                if (current.ObjectIDs.Contains(id) && (holds == null || holds(current))) return true;
                foreach (var memberId in current.ObjectIDs)
                {
                    if (objectsById.TryGetValue(memberId, out var member) && member is GH_Group child)
                        pending.Push(child);
                }
            }
            return false;
        }

        private bool IsCurrentCanvasDocument()
        {
            return _canvas != null && ReferenceEquals(Instances.ActiveCanvas, _canvas)
                && ReferenceEquals(_canvas.Document, _document);
        }

        private void ClearDragState()
        {
            _positionsAtMouseDown.Clear();
            _groupBoundsAtMouseDown.Clear();
            _blobFootprintsAtMouseDown.Clear();
            _addedObjectIds.Clear();
            _hasMouseDownSnapshot = false;
            _undoCountAtMouseDown = 0;
        }

        private void ClearSettledLayout()
        {
            _exitBaselineBounds.Clear();
            _settledGroupBounds.Clear();
            _settledGroupMembers.Clear();
            _settledObjectPositions.Clear();
            _cachedLeafBounds.Clear();
            _hiddenGroupMembers.Clear();
            _reanchoredObjects.Clear();
            _newGroupIdsSinceSettled.Clear();
            _newObjectIdsSinceSettled.Clear();
            _acceptedPlacements.Clear();
            _deletedPlacements.Clear();
            _pendingTargetEdits.Clear();
            _editVersion = 0;
            _observedTargets.Clear();
            _hasSettledLayout = false;
        }

        private void CaptureTargetEdits()
        {
            // Observe each edit once, even across multiple insertions. Keep the
            // settled geometry separate so pending translations are preserved.
            // Edits first seen together have no reliable ordering. Give them
            // one timestamp so group iteration order cannot override a manual link.
            var observedAt = _editVersion + 1;
            foreach (var region in _groups) ObserveTarget(region.Group, observedAt);
        }

        // A group can gain its first members or lose its last ones without a document
        // notification, so the visible region cache alone would miss it.
        private void CaptureAllTargetEdits()
        {
            var observedAt = _editVersion + 1;
            foreach (var group in DocumentIndex().Values.OfType<GH_Group>()) ObserveTarget(group, observedAt);
        }

        private void ObserveTarget(GH_Group group, long observedAt)
        {
            var id = group.InstanceGuid;
            if (IsAutoLocked(group))
            {
                _pendingTargetEdits.Remove(id);
                _observedTargets.Remove(id);
                return;
            }
            if (_observedTargets.TryGetValue(id, out var previous) && previous.SetEquals(group.ObjectIDs)) return;
            var members = new HashSet<Guid>(group.ObjectIDs);
            _observedTargets[id] = members;
            // A group first seen empty has not been edited, but its first members will be.
            if (previous == null && members.Count == 0) return;
            _editVersion = observedAt;
            if (previous == null || !members.IsSubsetOf(previous))
                _pendingTargetEdits[id] = observedAt;
            if (previous == null) return;
            // Native additions and removals both establish an explicit placement.
            // The previous set may also be the settled geometry snapshot.
            var changed = new HashSet<Guid>(previous);
            changed.SymmetricExceptWith(members);
            foreach (var member in changed)
                if (_settledObjectPositions.ContainsKey(member))
                    _acceptedPlacements[member] = observedAt;
        }

        private void RememberSettledLayout(bool preserveExitBaselines = false, SelectionContext carried = null, HashSet<Guid> scope = null)
        {
            UpdateExitBaselines(!preserveExitBaselines, carried);
            _observedTargets.Clear();
            _settledGroupBounds.Clear();
            _settledGroupMembers.Clear();
            foreach (var group in _groups)
            {
                _settledGroupBounds[group.Id] = group.Bounds;
                _settledGroupMembers[group.Id] = new HashSet<Guid>(group.Group.ObjectIDs);
                group.CachedMembers = _settledGroupMembers[group.Id];
                if (!IsAutoLocked(group.Group)) _observedTargets[group.Id] = _settledGroupMembers[group.Id];
            }

            if (scope == null)
            {
                _settledObjectPositions.Clear();
                _cachedLeafBounds.Clear();
            }
            foreach (var obj in DocumentIndex().Values)
            {
                if (!IsManagedObject(obj) || (scope != null && !scope.Contains(obj.InstanceGuid))) continue;
                _settledObjectPositions[obj.InstanceGuid] = GetMovementPosition(obj);
                _cachedLeafBounds[obj.InstanceGuid] = obj.Attributes.Bounds;
            }

            _reanchoredObjects.Clear();
            if (scope == null)
            {
                _newGroupIdsSinceSettled.Clear();
                _newObjectIdsSinceSettled.Clear();
            }
            else
            {
                // An unrelated insertion may still be waiting for its final pivot.
                // Format reports only the objects it placed, never whole groups.
                _newObjectIdsSinceSettled.ExceptWith(scope);
            }
            _hasSettledLayout = true;
        }

        private void SyncSettledGroups()
        {
            if (!_hasSettledLayout)
            {
                return;
            }

            var currentIds = new HashSet<Guid>(_groups.Select(group => group.Id));
            foreach (var missingId in _settledGroupBounds.Keys.Where(id => !currentIds.Contains(id)).ToList())
            {
                _settledGroupBounds.Remove(missingId);
                _settledGroupMembers.Remove(missingId);
            }

            foreach (var group in _groups)
            {
                if (!_settledGroupBounds.ContainsKey(group.Id))
                {
                    _settledGroupBounds[group.Id] = group.Bounds;
                    _settledGroupMembers[group.Id] = new HashSet<Guid>(group.Group.ObjectIDs);
                }
            }
        }

        private void RestoreSettledGroupCache(SelectionContext externalContext, MovementSnapshot snapshot)
        {
            _groups.Clear();
            var objectsById = DocumentIndex();
            var boundsById = new Dictionary<Guid, RectangleF>();
            var changedGroups = new HashSet<Guid>();
            // A parent can precede its pasted descendants in document order.
            if (_newGroupIdsSinceSettled.Count > 0 || _reanchoredObjects.Count > 0)
                foreach (var group in objectsById.Values.OfType<GH_Group>()) group.ExpireCaches();
            foreach (var group in objectsById.Values.OfType<GH_Group>())
            {
                var bounds = GetSettledGroupBounds(group, objectsById, boundsById, changedGroups,
                    new HashSet<Guid>(), externalContext, snapshot);
                if (bounds.Width > 0f && bounds.Height > 0f)
                {
                    _groups.Add(new GroupRegion(group, bounds));
                }
            }

            _groups.Sort((left, right) => left.Area.CompareTo(right.Area));
        }

        private RectangleF GetSettledGroupBounds(GH_Group group,
            Dictionary<Guid, IGH_DocumentObject> objectsById, Dictionary<Guid, RectangleF> boundsById,
            HashSet<Guid> changedGroups, HashSet<Guid> visiting, SelectionContext externalContext, MovementSnapshot snapshot)
        {
            var id = group.InstanceGuid;
            if (boundsById.TryGetValue(id, out var cached))
            {
                return cached;
            }
            // A group can contain both pasted and previously settled members.
            // Rebuild its initial outline from the appropriate anchor for each.
            var newGroup = _newGroupIdsSinceSettled.Contains(id);
            if (!visiting.Add(id))
            {
                return RectangleF.Empty;
            }

            _settledGroupMembers.TryGetValue(id, out var previousMembers);
            // Reconstruct affected outlines using updated object anchors
            // while retaining settled positions for pending component moves.
            var changed = newGroup || previousMembers == null || !previousMembers.SetEquals(group.ObjectIDs)
                || (_reanchoredObjects.Count > 0 && _reanchoredObjects.Overlaps(group.ObjectIDs));
            RectangleF? currentContent = null;
            RectangleF? settledContent = null;
            foreach (var memberId in group.ObjectIDs)
            {
                if (!objectsById.TryGetValue(memberId, out var member) || member.Attributes == null)
                {
                    continue;
                }

                var current = member is GH_Group child ? GetCurrentGroupBounds(child) : member.Attributes.Bounds;
                var settled = current;
                if (member is GH_Group childGroup)
                {
                    var childBounds = GetSettledGroupBounds(childGroup, objectsById, boundsById,
                        changedGroups, visiting, externalContext, snapshot);
                    changed |= changedGroups.Contains(memberId);
                    if (previousMembers != null && previousMembers.Contains(memberId))
                    {
                        settled = childBounds;
                    }
                }
                else if (newGroup && _newObjectIdsSinceSettled.Contains(memberId))
                {
                    // Insertion coordinates can precede the paste offset. Use the
                    // final position, frozen at mouse-down for an active drag.
                    if (snapshot != null && snapshot.ObjectPositions.TryGetValue(memberId, out var pasted))
                    {
                        var now = GetMovementPosition(member);
                        settled.Offset(pasted.X - now.X, pasted.Y - now.Y);
                    }
                }
                // For a new member, use its add-time position only when the whole group
                // translated. Otherwise preserve the manual membership at its current
                // position; Grasshopper does not report when that membership was edited.
                else if (((previousMembers != null && previousMembers.Contains(memberId))
                        || (_newObjectIdsSinceSettled.Contains(memberId)
                            && externalContext.IsCarriedGroup(id)))
                    && _settledObjectPositions.TryGetValue(memberId, out var position))
                {
                    var currentPosition = GetMovementPosition(member);
                    settled.Offset(position.X - currentPosition.X, position.Y - currentPosition.Y);
                }

                if (current.Width > 0f && current.Height > 0f)
                {
                    currentContent = currentContent.HasValue ? RectangleF.Union(currentContent.Value, current) : current;
                }
                if (settled.Width > 0f && settled.Height > 0f)
                {
                    settledContent = settledContent.HasValue ? RectangleF.Union(settledContent.Value, settled) : settled;
                }
            }

            RectangleF bounds;
            if (!changed && _settledGroupBounds.TryGetValue(id, out var previousBounds))
            {
                bounds = previousBounds;
            }
            else
            {
                changedGroups.Add(id);
                bounds = GetCurrentGroupBounds(group);
                if (previousMembers != null && currentContent.HasValue && settledContent.HasValue)
                {
                    // Respect manual membership edits, while keeping existing members at
                    // their settled positions. Reusing the expanded live outline would
                    // swallow the very external move we are trying to reconcile.
                    var current = currentContent.Value;
                    var settled = settledContent.Value;
                    bounds = RectangleF.FromLTRB(
                        bounds.Left + settled.Left - current.Left,
                        bounds.Top + settled.Top - current.Top,
                        bounds.Right + settled.Right - current.Right,
                        bounds.Bottom + settled.Bottom - current.Bottom);
                }
            }

            visiting.Remove(id);
            boundsById[id] = bounds;
            return bounds;
        }

        private static RectangleF GetCurrentGroupBounds(GH_Group group)
        {
            group.ExpireCaches();
            return group.Attributes?.Bounds ?? RectangleF.Empty;
        }

        private SelectionContext CreateExternalMovementContext(HashSet<Guid> eligibleIds, MovementSnapshot snapshot)
        {
            var objectsById = DocumentIndex();
            var translations = new Dictionary<Guid, PointF?>();
            var carriedIds = new HashSet<Guid>();
            foreach (var group in _document.Objects.OfType<GH_Group>())
            {
                if (GetGroupTranslation(group, eligibleIds, objectsById, translations,
                    new HashSet<Guid>(), snapshot).HasValue)
                {
                    carriedIds.Add(group.InstanceGuid);
                }
            }

            return new SelectionContext(carriedIds);
        }

        private PointF? GetGroupTranslation(GH_Group group, HashSet<Guid> eligibleIds,
            Dictionary<Guid, IGH_DocumentObject> objectsById, Dictionary<Guid, PointF?> translations,
            HashSet<Guid> visiting, MovementSnapshot snapshot)
        {
            if (translations.TryGetValue(group.InstanceGuid, out var cached))
            {
                return cached;
            }

            if (!_settledGroupMembers.TryGetValue(group.InstanceGuid, out var settledMembers))
            {
                return null;
            }

            if (!visiting.Add(group.InstanceGuid))
            {
                return null;
            }

            PointF? translation = null;
            foreach (var id in group.ObjectIDs)
            {
                // A member added after the last settled layout did not take part in
                // the group's earlier move, even if it was added at the destination.
                if (!settledMembers.Contains(id) || !objectsById.TryGetValue(id, out var obj))
                {
                    continue;
                }

                PointF? memberTranslation = null;
                if (obj is GH_Group child)
                {
                    var members = new HashSet<Guid>();
                    CollectLeafMembers(child, objectsById, new HashSet<Guid>(), members);
                    if (members.Count == 0)
                    {
                        continue;
                    }
                    memberTranslation = GetGroupTranslation(child, eligibleIds, objectsById,
                        translations, visiting, snapshot);
                }
                else if (!IsManagedObject(obj))
                {
                    continue;
                }
                else if (eligibleIds.Contains(id) && _settledObjectPositions.TryGetValue(id, out var previous))
                {
                    var position = snapshot != null && snapshot.ObjectPositions.TryGetValue(id, out var atMouseDown)
                        ? atMouseDown
                        : GetMovementPosition(obj);
                    memberTranslation = new PointF(position.X - previous.X, position.Y - previous.Y);
                }

                if (!memberTranslation.HasValue || memberTranslation.Value == PointF.Empty
                    || (translation.HasValue
                        && !GroupPlacementGeometry.TranslationsMatch(translation.Value, memberTranslation.Value)))
                {
                    translation = null;
                    break;
                }

                translation = translation ?? memberTranslation;
            }

            visiting.Remove(group.InstanceGuid);
            translations[group.InstanceGuid] = translation;
            return translation;
        }

        // Paste and duplicate can set a final pivot after ObjectsAdded. Until the
        // first settled layout, only a subsequent canvas drag should place those
        // objects. Keep grouped additions in the translation checks for carries.
        private IEnumerable<IGH_DocumentObject> ExternalMoveCandidates(List<IGH_DocumentObject> objects)
        {
            if (_newObjectIdsSinceSettled.Count == 0) return objects;
            var grouped = new HashSet<Guid>();
            foreach (var region in _groups)
            {
                if (_newGroupIdsSinceSettled.Contains(region.Id)) continue;
                foreach (var id in region.Group.ObjectIDs)
                    if (_newObjectIdsSinceSettled.Contains(id)) grouped.Add(id);
            }
            return objects.Where(obj => !_newObjectIdsSinceSettled.Contains(obj.InstanceGuid)
                || grouped.Contains(obj.InstanceGuid));
        }

        private void ProcessObjects(IList<IGH_DocumentObject> objects, bool refreshCache, bool expireOwner,
            SelectionContext selectionContext, bool mergeWithNativeDrag = false, bool reconcileExternalMoves = false,
            HashSet<Guid> externalObjectIds = null, MovementSnapshot externalSnapshot = null,
            HashSet<Guid> gestureMovedIds = null, bool refreshAll = false)
        {
            if (!_enabled || _handlingDrop || _document == null)
            {
                return;
            }

            try
            {
                _handlingDrop = true;
                LastChangeCount = 0;
                var undoCountBeforeProcessing = _document.UndoServer.UndoCount;
                var processedIds = new HashSet<Guid>(objects.Select(obj => obj.InstanceGuid));
                var movedIds = gestureMovedIds == null ? new HashSet<Guid>() : new HashSet<Guid>(gestureMovedIds);
                var carried = selectionContext;
                var destinations = selectionContext;
                var priorMoves = new HashSet<Guid>();
                if (reconcileExternalMoves && _hasSettledLayout)
                {
                    // Mouse-up already identified external moves against the
                    // pre-drag snapshot. A Refresh has no such gesture snapshot.
                    var pending = externalObjectIds != null
                        ? externalObjectIds.Select(id => DocumentIndex()[id]).ToList()
                        : ExternalMoveCandidates(GetManagedObjects())
                            .Where(obj => _settledObjectPositions.TryGetValue(obj.InstanceGuid, out var previous)
                                && previous != GetMovementPosition(obj))
                            .ToList();

                    if (pending.Count > 0)
                    {
                        // Scripts may expire layout without updating the bounds.
                        foreach (var obj in pending) obj.Attributes.PerformLayout();
                        movedIds.UnionWith(pending.Select(obj => obj.InstanceGuid));
                        processedIds.UnionWith(movedIds);
                        var external = CreateExternalMovementContext(externalObjectIds ?? movedIds, externalSnapshot);
                        priorMoves.UnionWith(externalObjectIds ?? movedIds);
                        RestoreSettledGroupCache(external, externalSnapshot);
                        if (externalSnapshot != null)
                        {
                            // A prior translation establishes the starting outline for
                            // an individual drag. Other pending exits use settled bounds.
                            for (var i = 0; i < _groups.Count; i++)
                            {
                                var group = _groups[i];
                                if (external.IsCarriedGroup(group.Id)
                                    && externalSnapshot.GroupBounds.TryGetValue(group.Id, out var bounds))
                                    _groups[i] = new GroupRegion(group.Group, bounds);
                            }
                            UpdateExitBaselines(false, external);
                        }
                        carried = new SelectionContext(new HashSet<Guid>(_groups
                            .Where(group => selectionContext.IsCarriedGroup(group.Id) || external.IsCarriedGroup(group.Id))
                            .Select(group => group.Id)));
                        if (externalSnapshot == null) destinations = carried;
                        refreshCache = false;
                    }
                }

                if (refreshCache) RebuildGroupCache();
                CaptureTargetEdits();
                var before = _groups.ToDictionary(group => group.Id);
                var exitReferences = CreateExitReferences();
                if (carried.HasCarriedGroups || priorMoves.Count > 0) RebuildGroupCache();

                // Record every affected group before mutating any of them. Host
                // callbacks may replace document objects synchronously during Undo
                // recording. Replan from the original geometry in that case.
                var recordedGroups = new HashSet<Guid>();
                for (var attempt = 0; ; attempt++)
                {
                    if (attempt > 3) throw new InvalidOperationException("Document kept changing during undo recording.");
                    var generation = _documentGeneration;
                    var index = DocumentIndex();
                    var plan = new MembershipPlan(index, before, _groups, exitReferences, _exitScale, movedIds, carried, destinations);
                    // Reconcile earlier moves first, without writing to the host.
                    // A later placement or drag sees the outline left by that move.
                    if (priorMoves.Count > 0)
                    {
                        foreach (var id in priorMoves)
                        {
                            // A new manual member can help establish a whole-group
                            // translation, but its insertion offset cannot reparent it.
                            if (gestureMovedIds?.Contains(id) == true || _newObjectIdsSinceSettled.Contains(id)) continue;
                            if (index.TryGetValue(id, out var obj) && IsPlaceable(obj))
                                plan.PlaceComponent(obj, carried);
                        }
                        plan.PlaceGroups(selectionContext, prior: true, snapshot: externalSnapshot);
                        plan.FreezeLandingRegions(externalSnapshot);
                    }
                    foreach (var id in processedIds)
                    {
                        if (!index.TryGetValue(id, out var obj) || !IsPlaceable(obj)) continue;
                        var native = gestureMovedIds?.Contains(id) == true;
                        if (!native && priorMoves.Contains(id)) continue;
                        if (refreshAll)
                        {
                            var accepted = _acceptedPlacements.TryGetValue(id, out var placedAt);
                            if (accepted && placedAt == _editVersion) continue;
                            plan.RefreshComponent(obj, carried, _pendingTargetEdits, accepted ? (long?)placedAt : null);
                        }
                        else plan.PlaceComponent(obj, native ? selectionContext : carried);
                    }
                    plan.PlaceGroups(selectionContext, prior: false);
                    plan.ProtectLastMembers(_settledObjectPositions);
                    foreach (var group in plan.AffectedGroups())
                    {
                        RecordGroupUndo(group, recordedGroups);
                        if (generation != _documentGeneration) break;
                    }
                    if (generation == _documentGeneration)
                    {
                        LastChangeCount = plan.Apply(Log);
                        break;
                    }
                    RebuildGroupCache();
                }

                RebuildGroupCache();
                RememberSettledLayout(preserveExitBaselines: expireOwner, carried: carried);
                foreach (var id in processedIds)
                {
                    if (!_settledObjectPositions.ContainsKey(id)) continue;
                    if (DocumentIndex().TryGetValue(id, out var processed) && processed.ComponentGuid != AnnotationId)
                        _acceptedPlacements[id] = _editVersion;
                    _deletedPlacements.Remove(id);
                }
                if (refreshAll) _pendingTargetEdits.Clear();

                if (LastChangeCount > 0)
                {
                    _document.IsModified = true;
                    Instances.InvalidateCanvas();
                }

                if (recordedGroups.Count > 0
                    && _document.UndoServer.UndoCount - undoCountBeforeProcessing == recordedGroups.Count)
                {
                    _document.UndoUtil.MergeRecords(recordedGroups.Count + (mergeWithNativeDrag ? 1 : 0));
                }

                Status = LastChangeCount > 0 ? $"Last: {LastChangeCount} membership update{(LastChangeCount == 1 ? "" : "s")}" : ActiveStatus;
                Log($"Processed {processedIds.Count} object(s), {LastChangeCount} membership change(s).");
            }
            finally
            {
                _handlingDrop = false;
            }

            if (expireOwner)
            {
                _owner?.ScheduleOutputRefresh();
            }
        }

        private void RebuildGroupCache()
        {
            _groups.Clear();
            _hiddenGroupMembers.Clear();

            if (_document == null)
            {
                return;
            }

            var groups = DocumentIndex().Values.OfType<GH_Group>().ToList();
            foreach (var group in groups) group.ExpireCaches();

            foreach (var group in groups)
            {
                // Locked groups still describe the document's topology and carried
                // subtrees. Apply the lock only at automatic destinations/mutations.
                if (TryCreateRegion(group, out var region, expireCaches: false))
                {
                    _groups.Add(region);
                }
                else _hiddenGroupMembers[group.InstanceGuid] = new HashSet<Guid>(group.ObjectIDs);
            }

            _groups.Sort((left, right) => left.Area.CompareTo(right.Area));
            Log($"Rebuilt group cache with {_groups.Count} group(s).");
        }

        private static bool IsAutoLocked(GH_Group group) =>
            group.NickName?.IndexOf(AutoLockToken, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool TryCreateRegion(GH_Group group, out GroupRegion region, bool expireCaches = true)
        {
            region = null;

            if (group == null)
            {
                return false;
            }

            if (group.Attributes == null)
            {
                group.CreateAttributes();
            }

            if (expireCaches) group.ExpireCaches();

            var bounds = group.Attributes?.Bounds ?? RectangleF.Empty;
            if (bounds.Width <= 0f || bounds.Height <= 0f)
            {
                return false;
            }

            region = new GroupRegion(group, bounds);
            return true;
        }

        private static RectangleF NestedFootprint(GroupRegion group)
        {
            if (group.Group.Border != GH_GroupBorder.Blob) return group.Bounds;
            var boxes = group.Group.ContentBoxes();
            return boxes.Count == 0 ? group.Bounds : RectangleF.Inflate(boxes.Aggregate(RectangleF.Union), 10, 10);
        }

        private SelectionContext CreateSelectionContext(IList<IGH_DocumentObject> movedObjects,
            HashSet<Guid> selectedIds, HashSet<Guid> selectedGroups)
        {
            if (movedObjects == null || movedObjects.Count == 0)
            {
                return SelectionContext.Empty;
            }

            var movedIds = new HashSet<Guid>(movedObjects.Select(obj => obj.InstanceGuid));
            var objectsById = DocumentIndex();
            var carriedGroupIds = new HashSet<Guid>();

            // A selected group whose entire contents moved is carried by Grasshopper.
            foreach (var group in _groups)
            {
                if (selectedGroups.Contains(group.Id))
                {
                    var carryIds = movedIds;
                    var members = new HashSet<Guid>();
                    CollectLeafMembers(group.Group, objectsById, new HashSet<Guid>(), members);
                    var movingMembers = members.Where(movedIds.Contains).ToList();
                    if (movingMembers.Count > 0 && movingMembers.All(id =>
                        _positionsAtMouseDown.TryGetValue(id, out var previous)
                        && GroupPlacementGeometry.TranslationsMatch(GetMovementPosition(objectsById[id]), previous)))
                    {
                        // On a sub-unit group drag, some layouts round back to their
                        // original pivots while others retain the fractional movement.
                        // A stationary member is compatible only when every moving
                        // member is within rounding distance of its starting pivot.
                        carryIds = new HashSet<Guid>(movedIds);
                        carryIds.UnionWith(members.Where(_positionsAtMouseDown.ContainsKey));
                    }
                    CollectCarriedGroups(group.Group, carryIds, objectsById,
                        new Dictionary<Guid, bool>(), carriedGroupIds);
                }
            }

            // Dragging a title moves the leaves without selecting them. Check each
            // ancestor independently, including wrappers above the selected title.
            var affected = new HashSet<Guid>(movedIds);
            IncludeContainingGroups(affected);
            foreach (var group in _groups)
            {
                if (affected.Contains(group.Id) && !carriedGroupIds.Contains(group.Id)
                    && MovesTogether(group.Group, selectedIds, movedIds, objectsById))
                {
                    carriedGroupIds.Add(group.Id);
                }
            }

            foreach (var groupId in carriedGroupIds)
            {
                Log($"Preserving carried group {groupId}.");
            }

            return carriedGroupIds.Count == 0
                ? SelectionContext.Empty
                : new SelectionContext(carriedGroupIds);
        }

        private static void CollectCarriedGroups(
            GH_Group group,
            HashSet<Guid> selectedIds,
            Dictionary<Guid, IGH_DocumentObject> objectsById,
            Dictionary<Guid, bool> completeGroups,
            HashSet<Guid> carriedGroupIds)
        {
            if (!IsCompleteSelectedGroup(group, selectedIds, objectsById, completeGroups, new HashSet<Guid>())
                || !carriedGroupIds.Add(group.InstanceGuid))
            {
                return;
            }

            foreach (var objectId in group.ObjectIDs)
            {
                if (objectsById.TryGetValue(objectId, out var obj) && obj is GH_Group childGroup)
                {
                    CollectCarriedGroups(childGroup, selectedIds, objectsById, completeGroups, carriedGroupIds);
                }
            }
        }

        private static bool IsCompleteSelectedGroup(
            GH_Group group,
            HashSet<Guid> selectedIds,
            Dictionary<Guid, IGH_DocumentObject> objectsById,
            Dictionary<Guid, bool> completeGroups,
            HashSet<Guid> visiting)
        {
            if (group == null)
            {
                return false;
            }

            var groupId = group.InstanceGuid;
            if (completeGroups.TryGetValue(groupId, out var cachedResult))
            {
                return cachedResult;
            }

            if (!visiting.Add(groupId))
            {
                completeGroups[groupId] = false;
                return false;
            }

            var isComplete = group.ObjectIDs.All(objectId =>
                IsCompleteSelectedMember(objectId, selectedIds, objectsById, completeGroups, visiting));

            visiting.Remove(groupId);
            completeGroups[groupId] = isComplete;
            return isComplete;
        }

        private static bool IsCompleteSelectedMember(
            Guid objectId,
            HashSet<Guid> selectedIds,
            Dictionary<Guid, IGH_DocumentObject> objectsById,
            Dictionary<Guid, bool> completeGroups,
            HashSet<Guid> visiting)
        {
            if (!objectsById.TryGetValue(objectId, out var obj))
            {
                return true;
            }

            // Empty descendants and objects without usable bounds do not participate
            // in movement tracking; they must not veto a carry of the visible members.
            return obj is GH_Group childGroup
                ? IsCompleteSelectedGroup(childGroup, selectedIds, objectsById, completeGroups, visiting)
                : !IsManagedObject(obj) || selectedIds.Contains(objectId);
        }

        private bool MovesTogether(GH_Group group, HashSet<Guid> selectedIds,
            HashSet<Guid> movedIds, Dictionary<Guid, IGH_DocumentObject> objectsById)
        {
            var members = new HashSet<Guid>();
            CollectLeafMembers(group, objectsById, new HashSet<Guid>(), members);
            if (members.Count == 0)
            {
                return false;
            }

            // A large child must not outvote an ancestor's stationary contents.
            // Keep the selected-majority shortcut for flat component groups only.
            var nested = group.ObjectIDs.Any(id => objectsById.TryGetValue(id, out var child)
                && child is GH_Group && _groupBoundsAtMouseDown.ContainsKey(id));
            var translations = new List<PointF>();
            var selected = new List<PointF>();
            foreach (var id in members)
            {
                if (!movedIds.Contains(id)
                    || !_positionsAtMouseDown.TryGetValue(id, out var previous)
                    || !objectsById.TryGetValue(id, out var obj))
                {
                    continue;
                }

                var current = GetMovementPosition(obj);
                var offset = new PointF(current.X - previous.X, current.Y - previous.Y);
                translations.Add(offset);
                if (!nested && selectedIds.Contains(id)) selected.Add(offset);
            }

            if (translations.Count == members.Count && translations.All(offset =>
                GroupPlacementGeometry.TranslationsMatch(translations[0], offset))) return true;
            return selected.Count > members.Count / 2 && selected.Any(translation => selected.Count(other =>
                GroupPlacementGeometry.TranslationsMatch(translation, other)) > members.Count / 2);
        }

        private static void CollectLeafMembers(GH_Group group,
            Dictionary<Guid, IGH_DocumentObject> objectsById, HashSet<Guid> visitedGroups,
            HashSet<Guid> members)
        {
            if (!visitedGroups.Add(group.InstanceGuid))
            {
                return;
            }

            foreach (var id in group.ObjectIDs)
            {
                if (!objectsById.TryGetValue(id, out var obj))
                {
                    continue;
                }

                if (obj is GH_Group child)
                {
                    CollectLeafMembers(child, objectsById, visitedGroups, members);
                }
                else if (IsManagedObject(obj))
                {
                    members.Add(id);
                }
            }
        }

        // Walk all parent links once, including shared children, hidden groups
        // and cycles. Only nested links need storing: direct leaf hits seed
        // the queue, and unrelated leaf memberships are never materialized.
        private void IncludeContainingGroups(HashSet<Guid> affected)
        {
            if (affected.Count == 0) return;
            var index = DocumentIndex();
            var parents = new Dictionary<Guid, List<Guid>>();
            foreach (var group in index.Values.OfType<GH_Group>())
            {
                foreach (var id in group.ObjectIDs)
                {
                    if (affected.Contains(id)) affected.Add(group.InstanceGuid);
                    else if (index.TryGetValue(id, out var member) && member is GH_Group)
                    {
                        if (!parents.TryGetValue(id, out var list))
                            parents[id] = list = new List<Guid>();
                        list.Add(group.InstanceGuid);
                    }
                }
            }
            if (parents.Count == 0) return;
            var pending = new Stack<Guid>(affected);
            while (pending.Count > 0)
            {
                if (!parents.TryGetValue(pending.Pop(), out var list)) continue;
                foreach (var parent in list)
                    if (affected.Add(parent)) pending.Push(parent);
            }
        }

        // Keep the last established outline, including the moving member's original
        // area. Partial drags never grow it: repeated nudges and one long drag share
        // an exit boundary, and distant members can move inward or sideways safely.
        // Carry, membership edits (also in descendants), Refresh, load and undo/redo
        // establish a new outline. The drag-start outline also limits the buffer
        // when the group has shrunk since the reference was taken.
        private void UpdateExitBaselines(bool reset, SelectionContext carried = null)
        {
            if (reset)
            {
                _exitBaselineBounds.Clear();
                foreach (var group in _groups) _exitBaselineBounds[group.Id] = group.Bounds;
                return;
            }

            var currentIds = new HashSet<Guid>(_groups.Select(group => group.Id));
            foreach (var id in _exitBaselineBounds.Keys.Where(id => !currentIds.Contains(id)).ToList())
                _exitBaselineBounds.Remove(id);

            var changedIds = new HashSet<Guid>(_groups.Where(group => !_settledGroupMembers.TryGetValue(group.Id, out var members)
                || !members.SetEquals(group.Group.ObjectIDs)).Select(group => group.Id));
            IncludeContainingGroups(changedIds);
            foreach (var group in _groups)
            {
                if (!_exitBaselineBounds.ContainsKey(group.Id)
                    || (carried != null && carried.IsCarriedGroup(group.Id))
                    || changedIds.Contains(group.Id))
                    _exitBaselineBounds[group.Id] = group.Bounds;
            }
        }

        private Dictionary<Guid, RectangleF> CreateExitReferences()
        {
            UpdateExitBaselines(false);
            return new Dictionary<Guid, RectangleF>(_exitBaselineBounds);
        }

        private static GroupRegion FindInnermostGroup(IEnumerable<GroupRegion> candidates,
            Func<GH_Group, Guid, bool> containsDescendant)
        {
            var ordered = candidates.OrderBy(region => region.Area).ThenBy(region => region.Id).ToList();
            return ordered.FirstOrDefault(region => !ordered.Any(other => other.Id != region.Id
                && containsDescendant(region.Group, other.Id)));
        }

        private static bool HasChildGroup(GH_Group group, Dictionary<Guid, IGH_DocumentObject> objectsById) =>
            group.ObjectIDs.Any(id => objectsById.TryGetValue(id, out var member) && member is GH_Group);

        private Dictionary<Guid, IGH_DocumentObject> DocumentIndex(bool logDuplicates = true) =>
            _eventIndex ?? (_eventIndex = BuildObjectIndex(_document.Objects, logDuplicates));

        private List<IGH_DocumentObject> GetManagedObjects()
        {
            return DocumentIndex().Values
                .Where(IsManagedObject)
                .ToList();
        }

        private static bool IsManagedObject(IGH_DocumentObject obj)
        {
            return obj != null && !(obj is GH_Group) && obj.Attributes != null
                && obj.Attributes.Bounds.Width > 0f && obj.Attributes.Bounds.Height > 0f;
        }

        // HopperDraw annotations are drawn over groups, not placed into them: only explicit
        // commands change their membership. They still count as contents of their group.
        private static readonly Guid AnnotationId = new Guid("96eaac68-5b6c-45a2-a21d-8d20720b58ed");

        private static bool IsPlaceable(IGH_DocumentObject obj) =>
            IsManagedObject(obj) && obj.ComponentGuid != AnnotationId;

        private static PointF GetMovementPosition(IGH_DocumentObject obj)
        {
            // A Scribble pivots at corner A, which moves when rotating in place.
            // Its center preserves rotation behavior; components use stable pivots
            // so label and layout changes do not masquerade as translations.
            return obj is GH_Scribble ? GroupPlacementGeometry.Center(obj.Attributes.Bounds) : obj.Attributes.Pivot;
        }

        // The native action restores the group but leaves a saved document
        // clean. Its Redo calls Internal_Undo again to swap the archived state.
        private sealed class MembershipAction : GH_GenericObjectAction
        {
            public MembershipAction(GH_Group group) : base(group) { }

            protected override void Internal_Undo(GH_Document document)
            {
                base.Internal_Undo(document);
                document.Modified();
            }
        }

        private void RecordGroupUndo(GH_Group group, HashSet<Guid> recordedGroups)
        {
            if (_document == null || group == null || !recordedGroups.Add(group.InstanceGuid))
            {
                return;
            }

            _document.UndoUtil.RecordEvent("HopperGroup membership", new MembershipAction(group));
        }

        internal void Guard(string where, Action action)
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                // Reset before doing any host work: even logging/output refresh can fail
                // while the document or canvas is being torn down.
                ClearDragState();
                ResetGroupTaps();
                _shortcutObjectIds.Clear();
                _pendingRemovalUndo = null;
                _handlingDrop = false;
                ClearSettledLayout();
                LastChangeCount = 0;
                Status = "Error - see Log";
                ReportError(where, error);
                try { _owner?.ScheduleOutputRefresh(); }
                catch (Exception refreshError) { ReportError("Error output refresh", refreshError); }
            }
            finally
            {
                _eventIndex = null;
            }
        }

        internal void ReportError(string where, Exception error)
        {
            var message = $"{where}: {error.GetType().Name}: {error.Message}";
            AppendLog(message);
            if (_reportedErrors.Add(error.GetType().FullName + ": " + error.Message))
            {
                try { Rhino.RhinoApp.WriteLine($"[HopperGroup] {message}"); }
                catch (Exception) { /* The Log output still holds the error if Rhino is unavailable. */ }
            }
        }

        private Dictionary<Guid, T> BuildObjectIndex<T>(IEnumerable<T> objects, bool logDuplicates = true)
            where T : IGH_DocumentObject
        {
            var result = new Dictionary<Guid, T>();
            foreach (var obj in objects)
            {
                if (obj == null) continue;
                if (result.ContainsKey(obj.InstanceGuid))
                {
                    if (logDuplicates) Log($"Duplicate object id {obj.InstanceGuid}; keeping the first object.");
                    continue;
                }
                result.Add(obj.InstanceGuid, obj);
            }
            return result;
        }

        private void AppendLog(string message)
        {
            _debugLog.Enqueue($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
            if (_debugLog.Count > DebugLogLineLimit) _debugLog.Dequeue();
        }

        private void Log(string message)
        {
            if (!_debug)
            {
                return;
            }

            AppendLog(message);
            Rhino.RhinoApp.WriteLine($"[HopperGroup] {message}");
        }

        private static string ObjectLabel(IGH_DocumentObject obj)
        {
            var name = string.IsNullOrWhiteSpace(obj.NickName) ? obj.Name : obj.NickName;
            return $"{name} ({obj.InstanceGuid})";
        }

        private sealed class MovementSnapshot
        {
            public MovementSnapshot(Dictionary<Guid, PointF> objectPositions, Dictionary<Guid, RectangleF> groupBounds,
                Dictionary<Guid, RectangleF> blobFootprints)
            {
                ObjectPositions = new Dictionary<Guid, PointF>(objectPositions);
                GroupBounds = new Dictionary<Guid, RectangleF>(groupBounds);
                BlobFootprints = new Dictionary<Guid, RectangleF>(blobFootprints);
            }

            public Dictionary<Guid, PointF> ObjectPositions { get; }
            public Dictionary<Guid, RectangleF> GroupBounds { get; }
            private Dictionary<Guid, RectangleF> BlobFootprints { get; }

            public RectangleF Footprint(GroupRegion group) =>
                BlobFootprints.TryGetValue(group.Id, out var box) || GroupBounds.TryGetValue(group.Id, out box)
                    ? box : NestedFootprint(group);
        }

        private sealed class GroupRegion
        {
            public GroupRegion(GH_Group group, RectangleF bounds)
            {
                Group = group;
                Nickname = group.NickName;
                Border = group.Border;
                Id = group.InstanceGuid;
                Bounds = bounds;
                Area = GroupPlacementGeometry.Area(bounds);
            }

            public GH_Group Group { get; }
            public string Nickname { get; }
            public GH_GroupBorder Border { get; }
            public HashSet<Guid> CachedMembers { get; set; }
            public Guid Id { get; }
            public RectangleF Bounds { get; }
            public float Area { get; }
        }

        private sealed class SelectionContext
        {
            public static readonly SelectionContext Empty = new SelectionContext(new HashSet<Guid>());

            private readonly HashSet<Guid> _carriedGroupIds;

            public SelectionContext(HashSet<Guid> carriedGroupIds)
            {
                _carriedGroupIds = carriedGroupIds;
            }

            public bool HasCarriedGroups => _carriedGroupIds.Count > 0;

            public bool IsCarriedGroup(Guid groupId)
            {
                return _carriedGroupIds.Contains(groupId);
            }
        }
    }
}
