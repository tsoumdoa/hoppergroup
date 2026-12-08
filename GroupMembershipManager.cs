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
    internal sealed class GroupMembershipManager : IDisposable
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
        private readonly List<GroupRegion> _groups = new List<GroupRegion>();
        private readonly Dictionary<Guid, PointF> _positionsAtMouseDown = new Dictionary<Guid, PointF>();
        private readonly Dictionary<Guid, RectangleF> _groupBoundsAtMouseDown = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, RectangleF> _settledGroupBounds = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, RectangleF> _exitBaselineBounds = new Dictionary<Guid, RectangleF>();
        private readonly Dictionary<Guid, HashSet<Guid>> _settledGroupMembers = new Dictionary<Guid, HashSet<Guid>>();
        private readonly Dictionary<Guid, PointF> _settledObjectPositions = new Dictionary<Guid, PointF>();
        private readonly HashSet<Guid> _newObjectIdsSinceSettled = new HashSet<Guid>();
        private readonly HashSet<Guid> _addedObjectIds = new HashSet<Guid>();
        private readonly HashSet<Guid> _shortcutObjectIds = new HashSet<Guid>();
        private readonly Queue<string> _debugLog = new Queue<string>();
        private HopperGroupComponent _owner;
        private GH_Document _document;
        private GH_Canvas _canvas;
        private IDisposable _nativeShortcut;
        private GH_UndoRecord _pendingRemovalUndo;
        private IGH_DocumentObject _pendingPlacement;
        private GH_UndoRecord _placementUndo;
        private bool _documentSubscribed;
        private readonly HashSet<string> _reportedErrors = new HashSet<string>();
        private bool _enabled;
        private bool _debug;
        private bool _handlingDrop;
        // Bumped on every ObjectsAdded/ObjectsDeleted so an index built during a pass
        // is rebuilt if a host callback changes the document mid-pass.
        private int _documentGeneration;
        private bool _hasMouseDownSnapshot;
        private bool _hasSettledLayout;
        private Point _mouseDownLocation;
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

            ProcessObjects(GetManagedObjects(_document.Objects), refreshCache: true, expireOwner: false,
                selectionContext: SelectionContext.Empty, reconcileExternalMoves: true);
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

            if (e.Operation == GH_UndoOperation.RecordAdded)
            {
                _pendingRemovalUndo = e.Record != null && e.Record.Actions.Any(action => action is GH_RemoveObjectAction)
                    ? e.Record : null;
                var placed = _pendingPlacement;
                _pendingPlacement = null;
                // InstantiateNewObject only expires the layout after moving the pivot.
                placed?.Attributes?.PerformLayout();
                // GH_Canvas.InstantiateNewObject (search popup, ribbon drop or click, file drop)
                // positions the object before ObjectsAdded, then records exactly this native Add.
                if (placed != null && e.Record != null && e.Record.Actions.Count == 1
                    && e.Record.Actions[0] is GH_AddObjectAction && e.Record.Name == "Add " + placed.Name
                    && _document.UndoServer.UndoGuids.FirstOrDefault() == e.Record.Guid && IsCurrentCanvasDocument()
                    && _addedObjectIds.Remove(placed.InstanceGuid) && IsManagedObject(placed)
                    && !_document.Objects.OfType<GH_Group>().Any(group => group.ObjectIDs.Contains(placed.InstanceGuid)))
                {
                    // Membership edits join the native Add record, so one Undo reverts both.
                    _placementUndo = e.Record;
                    try
                    {
                        ProcessObjects(new[] { placed }, refreshCache: true, expireOwner: true,
                            selectionContext: SelectionContext.Empty, reconcileExternalMoves: true);
                    }
                    finally
                    {
                        _placementUndo = null;
                    }
                }
                return;
            }
            if (e.Operation != GH_UndoOperation.Undo && e.Operation != GH_UndoOperation.Redo)
            {
                return;
            }

            _pendingRemovalUndo = null;
            // The host has restored both positions and membership. Treat that layout as
            // authoritative instead of interpreting the restored positions as external moves.
            ClearDragState();
            CancelShortcut();
            RebuildGroupCache();
            RememberSettledLayout();
            LastChangeCount = 0;
            Status = ActiveStatus;
            _owner?.ScheduleOutputRefresh();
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
            Log("Subscribed to active Grasshopper canvas mouse events.");
        }

        private void UnwireCanvas()
        {
            CancelShortcut();
            var shortcut = _nativeShortcut;
            _nativeShortcut = null;
            try
            {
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
            _documentGeneration++;
            if (!_enabled)
            {
                return;
            }

            var single = e.Objects.Count() == 1;
            // One quiet index per batch; each rejected event object is logged below.
            var objectsById = BuildObjectIndex(_document.Objects, logDuplicates: false);
            foreach (var obj in e.Objects.Where(obj => obj != null && !(obj is GH_Group)))
            {
                // Keep only the first document object with this id (by reference).
                if (!objectsById.TryGetValue(obj.InstanceGuid, out var first) || !ReferenceEquals(first, obj))
                {
                    Log($"Duplicate object id {obj.InstanceGuid}; keeping the first object.");
                    continue;
                }
                _addedObjectIds.Add(obj.InstanceGuid);
                if (single) _pendingPlacement = obj;
                if (_hasSettledLayout && IsManagedObject(obj))
                {
                    _settledObjectPositions[obj.InstanceGuid] = GetMovementPosition(obj);
                    _newObjectIdsSinceSettled.Add(obj.InstanceGuid);
                }
            }

            OnObjectsChanged(e);
        }

        private void OnObjectsDeleted(object sender, GH_DocObjectEventArgs e) =>
            Guard("OnObjectsDeleted", () => OnObjectsDeletedCore(sender, e));

        private void OnObjectsDeletedCore(object sender, GH_DocObjectEventArgs e)
        {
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
                _newObjectIdsSinceSettled.Remove(obj.InstanceGuid);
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

            var objectsById = BuildObjectIndex(_document.Objects);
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
                    removalUndo.Actions.Insert(0, new GH_GenericObjectAction(parent));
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

            RebuildGroupCache();
            _positionsAtMouseDown.Clear();
            foreach (var obj in GetManagedObjects(_document.Objects))
            {
                // Component bounds can resize during layout without translating the
                // object. Use its movement anchor separately from containment geometry.
                _positionsAtMouseDown[obj.InstanceGuid] = GetMovementPosition(obj);
            }

            _groupBoundsAtMouseDown.Clear();
            foreach (var group in _groups)
            {
                _groupBoundsAtMouseDown[group.Id] = group.Bounds;
            }

            _hasMouseDownSnapshot = true;
            _mouseDownLocation = e.Location;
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
                var objectsById = BuildObjectIndex(_document.Objects);
                var candidates = objectsById.Values.OfType<GH_Group>()
                    .Where(group => !_shortcutObjectIds.Contains(group.InstanceGuid));
                var target = FindShortcutTarget(candidates, point, objectsById);
                if (target != null && _hasMouseDownSnapshot
                    && Math.Abs(e.Location.X - _mouseDownLocation.X) <= 3
                    && Math.Abs(e.Location.Y - _mouseDownLocation.Y) <= 3
                    && GetManagedObjects(_document.Objects).All(obj =>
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

            var selection = _document.SelectedObjects();
            var selectedIds = new HashSet<Guid>(selection.Select(obj => obj.InstanceGuid));
            var managedObjects = GetManagedObjects(_document.Objects);
            var movedObjects = managedObjects
                .Where(obj => _hasMouseDownSnapshot
                    && _positionsAtMouseDown.TryGetValue(obj.InstanceGuid, out var previous)
                    && previous != GetMovementPosition(obj))
                .ToList();
            var selectedGroups = new HashSet<Guid>(selection.OfType<GH_Group>().Select(group => group.InstanceGuid));
            var groupMoved = _hasMouseDownSnapshot && e.Location != _mouseDownLocation
                && selectedGroups.Count > 0 && movedObjects.Count == 0
                && _groups.Any(group => selectedGroups.Contains(group.Id)
                    && _groupBoundsAtMouseDown.TryGetValue(group.Id, out var previous)
                    && GetCurrentGroupBounds(group.Group) != previous);
            var selectionContext = CreateSelectionContext(movedObjects, selectedIds, selectedGroups);
            // A placement alone cannot carry a group or replace manual membership.
            // Only new, ungrouped selections need processing without actual movement.
            var movedIds = new HashSet<Guid>(movedObjects.Select(obj => obj.InstanceGuid));
            var groupedIds = new HashSet<Guid>(_document.Objects.OfType<GH_Group>()
                .SelectMany(group => group.ObjectIDs));
            var objectsToProcess = managedObjects
                .Where(obj => movedIds.Contains(obj.InstanceGuid)
                    || (_addedObjectIds.Contains(obj.InstanceGuid) && selectedIds.Contains(obj.InstanceGuid)
                        && !groupedIds.Contains(obj.InstanceGuid)))
                .ToList();
            var nativeDragWasRecorded = _hasMouseDownSnapshot
                && _document.UndoServer.UndoCount == _undoCountAtMouseDown + 1
                && _document.UndoServer.UndoNames.FirstOrDefault() == NativeDragUndoName;
            var pendingExternalIds = new HashSet<Guid>(managedObjects
                .Where(obj => _settledObjectPositions.TryGetValue(obj.InstanceGuid, out var settled)
                    && settled != (_positionsAtMouseDown.TryGetValue(obj.InstanceGuid, out var atMouseDown)
                        ? atMouseDown
                        : GetMovementPosition(obj)))
                .Select(obj => obj.InstanceGuid));
            var externalSnapshot = pendingExternalIds.Count > 0 && _hasMouseDownSnapshot
                ? new MovementSnapshot(_positionsAtMouseDown, _groupBoundsAtMouseDown)
                : null;
            ClearDragState();

            if (objectsToProcess.Count == 0 && !groupMoved)
            {
                return;
            }

            ProcessObjects(objectsToProcess, refreshCache: groupMoved, expireOwner: true,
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

            if (e.KeyCode == Keys.Escape && _shortcutObjectIds.Count > 0)
            {
                CancelShortcut("Add to group cancelled");
                _owner?.ScheduleOutputRefresh();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.Handled)
            {
                ResetGroupTaps();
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
                BuildObjectIndex(_document.Objects))?.Group;
        }

        // Explicit shortcuts choose the smallest hit region, including locked groups.
        private static GroupRegion FindShortcutTarget(IEnumerable<GH_Group> candidates, PointF point,
            Dictionary<Guid, IGH_DocumentObject> objectsById)
        {
            // A candidate's outline can read an unselected child's cached outline.
            foreach (var group in objectsById.Values.OfType<GH_Group>()) group.ExpireCaches();
            return FindInnermostGroup(candidates
                .Select(group => TryCreateRegion(group, out var region, expireCaches: false) ? region : null)
                .Where(region => region != null && region.Bounds.Contains(point)), objectsById);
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
            ResetGroupTaps();
        }

        private void OnCanvasMouseWheel(object sender, MouseEventArgs e) =>
            Guard("OnCanvasMouseWheel", ResetGroupTaps);

        private void OnCanvasDocumentChanged(object sender, GH_CanvasDocumentChangedEventArgs e) =>
            Guard("OnCanvasDocumentChanged", () => OnCanvasDocumentChangedCore(sender, e));

        private void OnCanvasDocumentChangedCore(object sender, GH_CanvasDocumentChangedEventArgs e)
        {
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
            var objectsById = BuildObjectIndex(_document.Objects);
            var recordedGroups = new HashSet<Guid>();
            var changes = 0;
            foreach (var id in _shortcutObjectIds)
            {
                if (!objectsById.TryGetValue(id, out var obj) || obj == target || obj == _owner
                    || (obj is GH_Group child && GroupContainsDescendant(child, target.InstanceGuid, objectsById))
                    || target.ObjectIDs.Contains(id))
                {
                    continue;
                }
                RecordGroupUndo(target, recordedGroups);
                target.AddObject(id);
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
            _addedObjectIds.Clear();
            _pendingPlacement = null;
            _hasMouseDownSnapshot = false;
            _undoCountAtMouseDown = 0;
        }

        private void ClearSettledLayout()
        {
            _exitBaselineBounds.Clear();
            _settledGroupBounds.Clear();
            _settledGroupMembers.Clear();
            _settledObjectPositions.Clear();
            _newObjectIdsSinceSettled.Clear();
            _hasSettledLayout = false;
        }

        private void RememberSettledLayout(bool preserveExitBaselines = false, SelectionContext carried = null)
        {
            UpdateExitBaselines(!preserveExitBaselines, carried);
            _settledGroupBounds.Clear();
            _settledGroupMembers.Clear();
            foreach (var group in _groups)
            {
                _settledGroupBounds[group.Id] = group.Bounds;
                _settledGroupMembers[group.Id] = new HashSet<Guid>(group.Group.ObjectIDs);
            }

            _settledObjectPositions.Clear();
            foreach (var obj in GetManagedObjects(_document.Objects))
            {
                _settledObjectPositions[obj.InstanceGuid] = GetMovementPosition(obj);
            }

            _newObjectIdsSinceSettled.Clear();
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

        private void RestoreSettledGroupCache(SelectionContext externalContext)
        {
            _groups.Clear();
            var objectsById = BuildObjectIndex(_document.Objects);
            var boundsById = new Dictionary<Guid, RectangleF>();
            var changedGroups = new HashSet<Guid>();
            foreach (var group in objectsById.Values.OfType<GH_Group>())
            {
                var bounds = GetSettledGroupBounds(group, objectsById, boundsById, changedGroups,
                    new HashSet<Guid>(), externalContext);
                if (bounds.Width > 0f && bounds.Height > 0f)
                {
                    _groups.Add(new GroupRegion(group, bounds));
                }
            }

            _groups.Sort((left, right) => left.Area.CompareTo(right.Area));
        }

        private RectangleF GetSettledGroupBounds(GH_Group group,
            Dictionary<Guid, IGH_DocumentObject> objectsById, Dictionary<Guid, RectangleF> boundsById,
            HashSet<Guid> changedGroups, HashSet<Guid> visiting, SelectionContext externalContext)
        {
            var id = group.InstanceGuid;
            if (boundsById.TryGetValue(id, out var cached))
            {
                return cached;
            }
            if (!visiting.Add(id))
            {
                return RectangleF.Empty;
            }

            _settledGroupMembers.TryGetValue(id, out var previousMembers);
            var changed = previousMembers == null || !previousMembers.SetEquals(group.ObjectIDs);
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
                        changedGroups, visiting, externalContext);
                    changed |= changedGroups.Contains(memberId);
                    if (previousMembers != null && previousMembers.Contains(memberId))
                    {
                        settled = childBounds;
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
            var objectsById = BuildObjectIndex(_document.Objects);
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

        private void ProcessObjects(IList<IGH_DocumentObject> objects, bool refreshCache, bool expireOwner,
            SelectionContext selectionContext, bool mergeWithNativeDrag = false, bool reconcileExternalMoves = false,
            HashSet<Guid> externalObjectIds = null, MovementSnapshot externalSnapshot = null,
            HashSet<Guid> gestureMovedIds = null)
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
                var recordedGroups = new HashSet<Guid>();
                var processedIds = new HashSet<Guid>(objects.Select(obj => obj.InstanceGuid));
                selectionContext = selectionContext ?? SelectionContext.Empty;
                var carriedIds = new HashSet<Guid>(_groups.Where(group => selectionContext.IsCarriedGroup(group.Id))
                    .Select(group => group.Id));
                // A pass edits memberships, so one id-to-object index serves both phases
                // and membership queries stay live. Undo recording raises host events,
                // and a subscriber could add or replace objects mid-pass: rebuild the
                // index whenever the document generation has moved on.
                Dictionary<Guid, IGH_DocumentObject> objectsById = null;
                var indexGeneration = 0;
                Dictionary<Guid, IGH_DocumentObject> ObjectIndex()
                {
                    if (objectsById == null || indexGeneration != _documentGeneration)
                    {
                        objectsById = BuildObjectIndex(_document.Objects);
                        indexGeneration = _documentGeneration;
                    }
                    return objectsById;
                }
                // A group the user drags from also keeps its stationary members inside its exit reference.
                Dictionary<Guid, RectangleF> AroundStationaryMembers(Dictionary<Guid, RectangleF> references)
                {
                    if (!(gestureMovedIds?.Count > 0)) return references;
                    var extended = new Dictionary<Guid, RectangleF>(references);
                    var index = ObjectIndex();
                    foreach (var group in _groups.Where(group => !carriedIds.Contains(group.Id)
                        && extended.ContainsKey(group.Id)))
                    {
                        var members = new HashSet<Guid>();
                        CollectLeafMembers(group.Group, index, new HashSet<Guid>(), members);
                        if (!members.Overlaps(gestureMovedIds)) continue;
                        members.ExceptWith(gestureMovedIds);
                        // A member moved away by a script is departing, not stationary.
                        members.RemoveWhere(id => _settledObjectPositions.TryGetValue(id, out var settled)
                            && settled != GetMovementPosition(index[id]));
                        if (members.Count == 0) continue;
                        var stationary = members.Select(id => index[id].Attributes.Bounds).Aggregate(RectangleF.Union);
                        stationary.Inflate(GroupBoxPadding, GroupBoxPadding);
                        extended[group.Id] = RectangleF.Union(extended[group.Id], stationary);
                    }
                    return extended;
                }

                if (reconcileExternalMoves && _hasSettledLayout)
                {
                    var externallyMoved = GetManagedObjects(_document.Objects)
                        .Where(obj => (externalObjectIds != null && externalObjectIds.Contains(obj.InstanceGuid))
                            || (_settledObjectPositions.TryGetValue(obj.InstanceGuid, out var previous)
                                && previous != GetMovementPosition(obj)))
                        .ToList();

                    if (externallyMoved.Count > 0)
                    {
                        // A script may move a pivot and only expire the layout until the next repaint.
                        foreach (var obj in externallyMoved) obj.Attributes.PerformLayout();
                        var nativeMovedIds = new HashSet<Guid>(objects.Select(obj => obj.InstanceGuid));
                        var movedIds = new HashSet<Guid>(externallyMoved.Select(obj => obj.InstanceGuid));
                        processedIds.UnionWith(movedIds);
                        var externalContext = CreateExternalMovementContext(externalObjectIds ?? movedIds, externalSnapshot);
                        RestoreSettledGroupCache(externalContext);
                        if (externalSnapshot != null)
                        {
                            // A coherent translation before mouse-down establishes the boundary
                            // for the subsequent native drag. Other groups keep their settled bounds.
                            for (var i = 0; i < _groups.Count; i++)
                            {
                                var group = _groups[i];
                                if (externalContext.IsCarriedGroup(group.Id)
                                    && externalSnapshot.GroupBounds.TryGetValue(group.Id, out var bounds))
                                {
                                    _groups[i] = new GroupRegion(group.Group, bounds);
                                }
                            }
                            _groups.Sort((left, right) => left.Area.CompareTo(right.Area));
                        }
                        var combinedContext = new SelectionContext(new HashSet<Guid>(_groups
                            .Where(group => selectionContext.IsCarriedGroup(group.Id)
                                || externalContext.IsCarriedGroup(group.Id))
                            .Select(group => group.Id)));
                        carriedIds.UnionWith(_groups.Where(group => combinedContext.IsCarriedGroup(group.Id))
                            .Select(group => group.Id));
                        var boundsBeforeMove = _groups.ToDictionary(group => group.Id, group => group.Bounds);
                        var destinationContext = externalSnapshot == null ? combinedContext : selectionContext;
                        // A coherent external carry before mouse-down establishes a new
                        // baseline for the following native drag. Pending individual
                        // departures keep their old reference, never their live extents.
                        UpdateExitBaselines(false, externalSnapshot != null ? externalContext : null);
                        var settledExitReferences = CreateExitReferences();
                        var draggedExitReferences = AroundStationaryMembers(settledExitReferences);
                        foreach (var obj in externallyMoved)
                        {
                            // External carrying protects members only until a new native drag moves
                            // them individually. Carried destinations likewise freeze at mouse-down
                            // unless the group itself is being carried by the native drag.
                            var memberContext = externalSnapshot != null && nativeMovedIds.Contains(obj.InstanceGuid)
                                ? selectionContext
                                : combinedContext;
                            LastChangeCount += UpdateObjectMembership(obj, ObjectIndex(), recordedGroups, memberContext,
                                gestureMovedIds?.Contains(obj.InstanceGuid) == true ? draggedExitReferences : settledExitReferences,
                                destinationContext);
                        }

                        RebuildGroupCache();
                        if (combinedContext.HasCarriedGroups)
                        {
                            LastChangeCount += EnsureNestedGroupHierarchy(recordedGroups, destinationContext, boundsBeforeMove,
                                draggedExitReferences, combinedContext);
                            RebuildGroupCache();
                        }

                        // These objects were reconciled against their original boundaries. A second
                        // pass against expanded groups could immediately undo that decision.
                        objects = objects.Where(obj => !movedIds.Contains(obj.InstanceGuid)).ToList();
                        selectionContext = SelectionContext.Empty;
                    }
                }

                if (refreshCache)
                {
                    RebuildGroupCache();
                }

                var boundsBeforeCarriedGroupMove = selectionContext.HasCarriedGroups
                    ? _groups.ToDictionary(group => group.Id, group => group.Bounds)
                    : null;

                var gestureExitReferences = AroundStationaryMembers(CreateExitReferences());
                foreach (var obj in objects)
                {
                    LastChangeCount += UpdateObjectMembership(obj, ObjectIndex(), recordedGroups, selectionContext,
                        gestureExitReferences);
                }

                if (selectionContext.HasCarriedGroups)
                {
                    RebuildGroupCache();
                    LastChangeCount += EnsureNestedGroupHierarchy(recordedGroups, selectionContext, boundsBeforeCarriedGroupMove,
                        gestureExitReferences);
                    RebuildGroupCache();
                }
                else
                {
                    RebuildGroupCache();
                }

                RememberSettledLayout(preserveExitBaselines: expireOwner, carried: new SelectionContext(carriedIds));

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

            if (_document == null)
            {
                return;
            }

            var groups = BuildObjectIndex(_document.Objects).Values.OfType<GH_Group>().ToList();
            foreach (var group in groups) group.ExpireCaches();

            foreach (var group in groups)
            {
                // Locked groups still describe the document's topology and carried
                // subtrees. Apply the lock only at automatic destinations/mutations.
                if (TryCreateRegion(group, out var region, expireCaches: false))
                {
                    _groups.Add(region);
                }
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

        private int EnsureNestedGroupHierarchy(HashSet<Guid> recordedGroups, SelectionContext context,
            Dictionary<Guid, RectangleF> boundsBeforeMove, Dictionary<Guid, RectangleF> exitReferences,
            SelectionContext allMovedGroups = null)
        {
            var changes = 0;
            var objectsById = BuildObjectIndex(_document.Objects);
            var affectedContext = allMovedGroups ?? context;
            foreach (var child in _groups.Where(group => affectedContext.IsCarriedGroup(group.Id)))
            {
                var footprint = NestedFootprint(child);
                // Pending external moves still need their parent links reconciled. A group
                // carried by the current drag uses only that drag's context, so it can leave
                // a parent that translated earlier. Other groups keep their carried subtree.
                var childContext = context.IsCarriedGroup(child.Id) ? context : affectedContext;
                var currentParents = _groups.Where(parent => parent.Group.ObjectIDs.Contains(child.Id)).ToList();
                var hasCarriedParent = currentParents.Any(parent => childContext.IsCarriedGroup(parent.Id));

                RectangleF ParentBounds(GroupRegion parent) =>
                    boundsBeforeMove != null && boundsBeforeMove.TryGetValue(parent.Id, out var previous)
                        ? previous : parent.Bounds;
                // The durable exit reference does not stretch with repeated small drags.
                bool WithinExit(GroupRegion parent) => GroupPlacementGeometry.ExitBounds(
                    exitReferences.TryGetValue(parent.Id, out var reference) ? reference : ParentBounds(parent),
                    footprint, _exitScale).IntersectsWith(footprint);
                // A parent still around the child keeps it from unrelated overlaps; once it
                // leaves the outline or the exit zone, any enclosing group may take it.
                var enclosingParents = currentParents.Where(parent => !childContext.IsCarriedGroup(parent.Id)
                    && GroupPlacementGeometry.ContainsRectangle(ParentBounds(parent), footprint) && WithinExit(parent)).ToList();
                // Internal subtree links travel together. Only roots acquire a new
                // destination, and an existing descendant can never become a parent.
                var target = hasCarriedParent ? null : FindInnermostGroup(_groups.Where(parent => parent.Id != child.Id
                        && !IsAutoLocked(parent.Group)
                        && !childContext.IsCarriedGroup(parent.Id)
                        && GroupPlacementGeometry.ContainsRectangle(ParentBounds(parent), footprint)
                        && !GroupContainsDescendant(child.Group, parent.Id, objectsById)
                        && (!currentParents.Contains(parent) || enclosingParents.Contains(parent))
                        && enclosingParents.All(current => current.Id == parent.Id
                            || GroupContainsDescendant(current.Group, parent.Id, objectsById)))
                    .Select(parent => new GroupRegion(parent.Group, ParentBounds(parent))), objectsById);
                var retained = false;
                foreach (var parent in currentParents)
                {
                    if (IsAutoLocked(parent.Group) || childContext.IsCarriedGroup(parent.Id) || parent.Id == target?.Id
                        || (WithinExit(parent)
                            && (target == null || GroupContainsDescendant(target.Group, parent.Id, objectsById))))
                    {
                        retained = true;
                        continue;
                    }
                    RecordGroupUndo(parent.Group, recordedGroups);
                    parent.Group.RemoveObject(child.Id);
                    parent.Group.ExpireCaches();
                    changes++;
                    Log($"Removed nested group {child.Id} from {parent.Id}.");
                }
                if (!retained && target != null && !target.Group.ObjectIDs.Contains(child.Id))
                {
                    RecordGroupUndo(target.Group, recordedGroups);
                    target.Group.AddObject(child.Id);
                    target.Group.ExpireCaches();
                    changes++;
                    Log($"Nested group {child.Id} inside {target.Id}.");
                }
            }

            return changes;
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
            var objectsById = BuildObjectIndex(_document.Objects);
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

            // Dragging a component moves the selected components, even when Grasshopper
            // does not include their group in SelectedObjects. Keep a group together
            // when a strict majority of its components moved by the same amount.
            // A group's only component is also a majority: carry its group rather
            // than emptying it or flattening it into a destination group.
            foreach (var group in _groups)
            {
                if (HasMovingSelectedMajority(group.Group, selectedIds, movedIds, objectsById))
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

        private bool HasMovingSelectedMajority(GH_Group group, HashSet<Guid> selectedIds,
            HashSet<Guid> movedIds, Dictionary<Guid, IGH_DocumentObject> objectsById)
        {
            var members = new HashSet<Guid>();
            CollectLeafMembers(group, objectsById, new HashSet<Guid>(), members);
            if (members.Count == 0)
            {
                return false;
            }

            var translations = new List<PointF>();
            foreach (var id in members)
            {
                if (!selectedIds.Contains(id) || !movedIds.Contains(id)
                    || !_positionsAtMouseDown.TryGetValue(id, out var previous)
                    || !objectsById.TryGetValue(id, out var obj))
                {
                    continue;
                }

                var current = GetMovementPosition(obj);
                translations.Add(new PointF(current.X - previous.X, current.Y - previous.Y));
            }

            if (translations.Count <= members.Count / 2)
            {
                return false;
            }

            return translations.Any(translation => translations.Count(other =>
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

        // Keep the last established outline, including the moving member's original
        // area. Partial drags never grow it: repeated nudges and one long drag share
        // an exit boundary, and distant members can move inward or sideways safely.
        // Carry, membership edits (also in descendants), Refresh, load and undo/redo
        // establish a new outline. This deliberately preserves empty space after an
        // inward drag until one of those events; layout-only resizing also waits for
        // Refresh. State belongs to this manager and is cleared on document changes.
        private void UpdateExitBaselines(bool reset, SelectionContext carried = null)
        {
            var currentIds = new HashSet<Guid>(_groups.Select(group => group.Id));
            foreach (var id in _exitBaselineBounds.Keys.Where(id => !currentIds.Contains(id)).ToList())
                _exitBaselineBounds.Remove(id);

            var changedIds = _groups.Where(group => !_settledGroupMembers.TryGetValue(group.Id, out var members)
                || !members.SetEquals(group.Group.ObjectIDs)).Select(group => group.Id).ToList();
            var objectsById = BuildObjectIndex(_document.Objects);
            foreach (var group in _groups)
            {
                if (reset || !_exitBaselineBounds.ContainsKey(group.Id)
                    || (carried != null && carried.IsCarriedGroup(group.Id))
                    || changedIds.Any(id => id == group.Id || GroupContainsDescendant(group.Group, id, objectsById)))
                    _exitBaselineBounds[group.Id] = group.Bounds;
            }
        }

        private Dictionary<Guid, RectangleF> CreateExitReferences()
        {
            UpdateExitBaselines(false);
            return new Dictionary<Guid, RectangleF>(_exitBaselineBounds);
        }

        private int UpdateObjectMembership(IGH_DocumentObject obj, Dictionary<Guid, IGH_DocumentObject> objectsById,
            HashSet<Guid> recordedGroups, SelectionContext selectionContext, Dictionary<Guid, RectangleF> exitReferences,
            SelectionContext destinationContext = null)
        {
            if (!IsManagedObject(obj))
            {
                return 0;
            }

            var center = GroupPlacementGeometry.Center(obj.Attributes.Bounds);
            var currentGroups = _groups
                .Where(region => region.Group.ObjectIDs.Contains(obj.InstanceGuid))
                .ToList();
            RectangleF ExitBounds(GroupRegion region) => GroupPlacementGeometry.ExitBounds(
                exitReferences[region.Id], obj.Attributes.Bounds, _exitScale);
            var protectedGroups = currentGroups.Where(region => !selectionContext.IsCarriedGroup(region.Id)
                && ExitBounds(region).Contains(center)).ToList();
            // Groups the object certainly leaves. An ancestor that reaches the
            // object only through them no longer holds it, so it may receive it.
            var departing = new HashSet<Guid>(currentGroups.Where(region => !IsAutoLocked(region.Group)
                && !selectionContext.IsCarriedGroup(region.Id) && !ExitBounds(region).Contains(center))
                .Select(region => region.Id));
            var target = FindInnermostContainingGroup(center, destinationContext ?? selectionContext, objectsById,
                // A locked descendant cannot be an automatic destination, but its
                // leaves still belong to its ancestors indirectly. Do not duplicate
                // them as direct members when dragging or refreshing that subtree.
                region => (currentGroups.Contains(region)
                        || !GroupContainsDescendant(region.Group, obj.InstanceGuid, objectsById,
                            holder => !departing.Contains(holder.InstanceGuid)))
                    && (!currentGroups.Contains(region) || selectionContext.IsCarriedGroup(region.Id)
                        || ExitBounds(region).Contains(center))
                    // Geometry selects destinations; only explicit, cycle-safe
                    // membership traversal can grant the descendant exception.
                    && protectedGroups.All(current => current.Id == region.Id
                        || GroupContainsDescendant(current.Group, region.Id, objectsById)));

            var changes = 0;
            var retainedMembership = false;

            foreach (var current in currentGroups)
            {
                var exitBounds = ExitBounds(current);
                if (IsAutoLocked(current.Group) || selectionContext.IsCarriedGroup(current.Id)
                    || (target != null && current.Id == target.Id)
                    || (exitBounds.Contains(center)
                        && (target == null || GroupContainsDescendant(target.Group, current.Id, objectsById))))
                {
                    retainedMembership = true;
                    continue;
                }

                RecordGroupUndo(current.Group, recordedGroups);
                current.Group.RemoveObject(obj.InstanceGuid);
                current.Group.ExpireCaches();
                changes++;
                Log($"Removed {ObjectLabel(obj)} from group {current.Id}.");
            }

            if (target != null && !retainedMembership && !target.Group.ObjectIDs.Contains(obj.InstanceGuid))
            {
                RecordGroupUndo(target.Group, recordedGroups);
                target.Group.AddObject(obj.InstanceGuid);
                target.Group.ExpireCaches();
                changes++;
                Log($"Added {ObjectLabel(obj)} to group {target.Id}.");
            }

            return changes;
        }

        private GroupRegion FindInnermostContainingGroup(PointF point, SelectionContext selectionContext,
            Dictionary<Guid, IGH_DocumentObject> objectsById, Func<GroupRegion, bool> eligible)
        {
            if (!selectionContext.HasCarriedGroups)
            {
                // _groups is area-sorted: a smallest hit without child groups is final.
                var hits = _groups.Where(region => !IsAutoLocked(region.Group)
                    && region.Bounds.Contains(point) && eligible(region));
                var first = hits.FirstOrDefault();
                return first == null || !HasChildGroup(first.Group, objectsById) ? first
                    : FindInnermostGroup(hits, objectsById);
            }

            // A carried group receives new members at its destination, not its old footprint.
            return FindInnermostGroup(_groups
                .Where(region => !IsAutoLocked(region.Group) && eligible(region))
                .Select(region => selectionContext.IsCarriedGroup(region.Id)
                    ? new GroupRegion(region.Group, GetCurrentGroupBounds(region.Group))
                    : region)
                .Where(region => region.Bounds.Contains(point)), objectsById);
        }

        private static GroupRegion FindInnermostGroup(IEnumerable<GroupRegion> candidates,
            Dictionary<Guid, IGH_DocumentObject> objectsById)
        {
            var ordered = candidates.OrderBy(region => region.Area).ToList();
            return ordered.FirstOrDefault(region => !HasChildGroup(region.Group, objectsById)
                || !ordered.Any(other => other.Id != region.Id
                    && GroupContainsDescendant(region.Group, other.Id, objectsById)));
        }

        private static bool HasChildGroup(GH_Group group, Dictionary<Guid, IGH_DocumentObject> objectsById) =>
            group.ObjectIDs.Any(id => objectsById.TryGetValue(id, out var member) && member is GH_Group);

        private List<IGH_DocumentObject> GetManagedObjects(IEnumerable<IGH_DocumentObject> objects)
        {
            return BuildObjectIndex(objects).Values
                .Where(IsManagedObject)
                .ToList();
        }

        private static bool IsManagedObject(IGH_DocumentObject obj)
        {
            return obj != null && !(obj is GH_Group) && obj.Attributes != null
                && obj.Attributes.Bounds.Width > 0f && obj.Attributes.Bounds.Height > 0f;
        }

        private static PointF GetMovementPosition(IGH_DocumentObject obj)
        {
            // A Scribble pivots at corner A, which moves when rotating in place.
            // Its center preserves rotation behavior; components use stable pivots
            // so label and layout changes do not masquerade as translations.
            return obj is GH_Scribble ? GroupPlacementGeometry.Center(obj.Attributes.Bounds) : obj.Attributes.Pivot;
        }

        private void RecordGroupUndo(GH_Group group, HashSet<Guid> recordedGroups)
        {
            if (_document == null || group == null || !recordedGroups.Add(group.InstanceGuid))
            {
                return;
            }

            if (_placementUndo != null)
                _placementUndo.AddAction(new GH_GenericObjectAction(group));
            else
                _document.UndoUtil.RecordGenericObjectEvent("HopperGroup membership", group);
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
            public MovementSnapshot(Dictionary<Guid, PointF> objectPositions, Dictionary<Guid, RectangleF> groupBounds)
            {
                ObjectPositions = new Dictionary<Guid, PointF>(objectPositions);
                GroupBounds = new Dictionary<Guid, RectangleF>(groupBounds);
            }

            public Dictionary<Guid, PointF> ObjectPositions { get; }
            public Dictionary<Guid, RectangleF> GroupBounds { get; }
        }

        private sealed class GroupRegion
        {
            public GroupRegion(GH_Group group, RectangleF bounds)
            {
                Group = group;
                Id = group.InstanceGuid;
                Bounds = bounds;
                Area = GroupPlacementGeometry.Area(bounds);
            }

            public GH_Group Group { get; }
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
