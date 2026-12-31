using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.GUI.Canvas;
using HopperGroup;

// Minimal host doubles. Group rectangles follow member rectangles, as in Grasshopper.
// These tests compile the real manager and component sources against host doubles.
#if !REAL_WINFORMS
namespace System.Windows.Forms
{
    public static class SystemInformation { public static int DoubleClickTime = 500; }
    // Screen coordinates map to canvas client coordinates through GH_Canvas.ScreenOrigin.
    public static class Control
    {
        public static readonly Point Hidden = new(-100000, -100000);
        public static Point MousePosition = Hidden;
        public static Keys ModifierKeys;
        public static MouseButtons MouseButtons;
    }
    public enum MouseButtons { None, Left, Right }
    [Flags]
    public enum Keys { None = 0, Escape = 27, G = 71, H = 72, F6 = 117, Shift = 65536, Control = 131072, Alt = 262144 }
    public class KeyEventArgs : EventArgs
    {
        public KeyEventArgs() { }
        public KeyEventArgs(Keys key) { KeyCode = key; }
        public Keys KeyCode { get; set; }
        public Keys Modifiers { get; set; }
        public bool Handled { get; set; }
        public bool SuppressKeyPress { get; set; }
    }
    public class MouseEventArgs : EventArgs
    {
        public MouseButtons Button
        {
            get;
            set;
        } = MouseButtons.Left;
        public Point Location
        {
            get;
            set;
        }
    }
}
#endif
namespace Grasshopper
{
    public static class Instances
    {
        public static GH_Canvas ActiveCanvas;
        public static Exception InvalidateError;
        public static void InvalidateCanvas()
        {
            if (InvalidateError != null) throw InvalidateError;
        }
    }
}
namespace Grasshopper.GUI.Canvas
{
    public class GH_Viewport
    {
        public float Zoom = 1;
        public PointF Offset;
        public PointF UnprojectPoint(PointF point) => new((point.X - Offset.X) / Zoom, (point.Y - Offset.Y) / Zoom);
    }
    public class GH_CanvasDocumentChangedEventArgs : EventArgs
    {
        public GH_Document OldDocument, NewDocument;
    }
#if !REAL_WINFORMS
    public class GH_Canvas
    {
        public GH_Viewport Viewport { get; } = new();
        public Rectangle ClientRectangle { get; set; } = new(-10000, -10000, 20000, 20000);
        public Point ScreenOrigin { get; set; }
        public Point PointToClient(Point screen) => new(screen.X - ScreenOrigin.X, screen.Y - ScreenOrigin.Y);
        public static System.Windows.Forms.Keys NavigationPanLeft, NavigationPanRight,
            NavigationPanUp, NavigationPanDown, NavigationZoomIn, NavigationZoomOut;
        public bool ModifiersEnabled { get; set; } = true;
        public bool IsActiveInteraction, IsActiveWidget, IsActiveObject;
        public GH_Document Document;
        public bool Focused { get; set; } = true;
        public event EventHandler LostFocus;
        public event EventHandler<GH_CanvasDocumentChangedEventArgs> DocumentChanged;
        public event EventHandler<System.Windows.Forms.MouseEventArgs> MouseWheel;
        public event EventHandler<System.Windows.Forms.MouseEventArgs> MouseDown, MouseUp;
        public event EventHandler<System.Windows.Forms.KeyEventArgs> KeyDown;
        public event EventHandler<System.Windows.Forms.KeyEventArgs> KeyUp;
        public int HandlerCount => (MouseDown?.GetInvocationList().Length ?? 0) + (MouseUp?.GetInvocationList().Length ?? 0)
            + (KeyDown?.GetInvocationList().Length ?? 0)
            + (KeyUp?.GetInvocationList().Length ?? 0) + (LostFocus?.GetInvocationList().Length ?? 0)
            + (DocumentChanged?.GetInvocationList().Length ?? 0) + (MouseWheel?.GetInvocationList().Length ?? 0);
        public void ChangeDocument(GH_Document document)
        {
            var previous = Document;
            Document = document;
            DocumentChanged?.Invoke(this, new GH_CanvasDocumentChangedEventArgs { OldDocument = previous, NewDocument = document });
        }
        public void Wheel() => MouseWheel?.Invoke(this, new System.Windows.Forms.MouseEventArgs());
        public void Down(Point? location = null) => MouseDown?.Invoke(this, new System.Windows.Forms.MouseEventArgs { Location = location ?? new Point(0, 0) });
        public void Up() => MouseUp?.Invoke(this, new System.Windows.Forms.MouseEventArgs { Location = new Point(100, 0) });
        public void ClickUp(Point? location = null) => MouseUp?.Invoke(this, new System.Windows.Forms.MouseEventArgs { Location = location ?? new Point(0, 0) });
        public System.Windows.Forms.KeyEventArgs Press(System.Windows.Forms.Keys key, System.Windows.Forms.Keys modifiers = System.Windows.Forms.Keys.None)
        {
            var args = new System.Windows.Forms.KeyEventArgs { KeyCode = key, Modifiers = modifiers };
            KeyDown?.Invoke(this, args);
            return args;
        }
        public void Release(System.Windows.Forms.Keys key) => KeyUp?.Invoke(this, new System.Windows.Forms.KeyEventArgs { KeyCode = key });
        public void TapG() { Press(System.Windows.Forms.Keys.G); Release(System.Windows.Forms.Keys.G); }
        public void GG() { TapG(); TapG(); }
        public void Blur() { Focused = false; LostFocus?.Invoke(this, EventArgs.Empty); }
        public void Escape() => KeyDown?.Invoke(this, new System.Windows.Forms.KeyEventArgs { KeyCode = System.Windows.Forms.Keys.Escape });
    }
#endif
}
namespace Grasshopper.Kernel
{
    public abstract class GH_AssemblyInfo
    {
        public virtual string Name => "";
        public virtual Bitmap Icon => null;
        public virtual Guid Id => Guid.Empty;
        public virtual string Description => "";
        public virtual string AuthorName => "";
        public virtual string AuthorContact => "";
        public virtual string AssemblyVersion => "";
    }
    public class Attributes
    {
        private RectangleF bounds;
        public Func<RectangleF> Compute;
        public Action Layout;
        public PointF Pivot { get; set; }
        public void PerformLayout() => Layout?.Invoke();
        public RectangleF Bounds
        {
            get => Compute == null ? bounds : Compute();
            set => bounds = value;
        }
    }
    public interface IGH_DocumentObject
    {
        Guid ComponentGuid { get; }
        Guid InstanceGuid
        {
            get;
        }
        Attributes Attributes
        {
            get;
        }
        string Name
        {
            get;
        }
        string NickName
        {
            get;
        }
    }
    public class Obj : IGH_DocumentObject
    {
        public virtual Guid ComponentGuid => Guid.Empty;
        public Guid InstanceGuid
        {
            get; set;
        } = Guid.NewGuid();
        public Attributes Attributes
        {
            get;
        } = new Attributes();
        public string Name => "object";
        public string NickName { get; set; } = "object";
        public Obj(float x = 0, float y = 0)
        {
            Attributes.Pivot = new PointF(x, y);
            Attributes.Bounds = new RectangleF(x, y, 10, 10);
        }
        public void Move(float dx)
        {
            Attributes.Pivot = new PointF(Attributes.Pivot.X + dx, Attributes.Pivot.Y);
            var r = Attributes.Bounds;
            r.Offset(dx, 0);
            Attributes.Bounds = r;
        }
    }
    public class GH_DocObjectEventArgs : EventArgs
    {
        public List<IGH_DocumentObject> Objects = new();
    }
    public enum GH_UndoOperation { ClearUndoStack, ClearRedoStack, RecordAdded, RecordRemoved, Undo, Redo }
    public enum GH_ObjectEventType { Enabled }
    public class GH_ObjectChangedEventArgs : EventArgs
    {
        public GH_ObjectEventType Type;
    }
    public class GH_DocUndoEventArgs : EventArgs
    {
        public GH_UndoOperation Operation;
        public Grasshopper.Kernel.Undo.GH_UndoRecord Record;
    }
    public class UndoServer
    {
        public List<string> UndoNames = new();
        public List<Grasshopper.Kernel.Undo.GH_UndoRecord> UndoRecords = new();
        public List<Guid> UndoGuids => UndoRecords.Select(record => record.Guid).ToList();
        public int UndoCount => UndoNames.Count;
    }
    public class UndoUtil
    {
        private UndoServer s;
        public UndoUtil(UndoServer server)
        {
            s = server;
        }
        // The host raises UndoStateChanged synchronously while recording; tests hook
        // that moment here to mutate the document mid-pass.
        public Action<string, GH_Group> Recorded;
        public Undo.Actions.GH_GenericObjectAction LastAction;
        public void RecordEvent(string name, Undo.Actions.GH_GenericObjectAction action)
        {
            LastAction = action;
            s.UndoNames.Insert(0, name);
            Recorded?.Invoke(name, action.Group);
        }
        public void MergeRecords(int n)
        {
            if (n > 1 && n <= s.UndoCount) s.UndoNames.RemoveRange(0, n - 1);
        }
    }
    public class GH_Document
    {
        public List<IGH_DocumentObject> Objects = new(), Selection = new();
        public UndoServer UndoServer = new();
        public UndoUtil UndoUtil;
        public GH_Document()
        {
            UndoUtil = new(UndoServer);
        }
        public Exception ScheduleError;
        public int ScheduleCount;
        public bool DeferSolutions;
        public readonly Queue<Action<GH_Document>> ScheduledSolutions = new();
        public void ScheduleSolution(int delay, Action<GH_Document> callback)
        {
            if (ScheduleError != null) throw ScheduleError;
            ScheduleCount++;
            if (DeferSolutions) ScheduledSolutions.Enqueue(callback);
            else callback(this);
        }
        public bool IsModified;
        public void Modified() => IsModified = true;
        public event EventHandler<GH_DocObjectEventArgs> ObjectsAdded, ObjectsDeleted;
        public event EventHandler<GH_DocUndoEventArgs> UndoStateChanged;
        public int HandlerCount => (ObjectsAdded?.GetInvocationList().Length ?? 0)
            + (ObjectsDeleted?.GetInvocationList().Length ?? 0) + (UndoStateChanged?.GetInvocationList().Length ?? 0);
        // Tests restore the recorded layout first, matching the host's completed Undo/Redo event.
        public void RaiseUndoStateChanged(GH_UndoOperation operation) =>
            UndoStateChanged?.Invoke(this, new GH_DocUndoEventArgs { Operation = operation });
        public Exception SelectionError;
        public List<IGH_DocumentObject> SelectedObjects()
        {
            if (SelectionError != null) throw SelectionError;
            return Selection;
        }
        public void Add(IGH_DocumentObject obj)
        {
            Objects.Add(obj);
            if (obj is GH_Component component) component.AddedToDocument(this);
            ObjectsAdded?.Invoke(this, new GH_DocObjectEventArgs { Objects = new() { obj } });
        }
        // UndoUtil.RecordEvent for a change to existing objects, such as a layout.
        public void Record(string name, params Grasshopper.Kernel.Undo.IGH_UndoAction[] actions)
        {
            var record = new Grasshopper.Kernel.Undo.GH_UndoRecord { Name = name };
            RecordLayout(record, actions);
        }
        public void RecordLayout(Grasshopper.Kernel.Undo.GH_UndoRecord record, params Grasshopper.Kernel.Undo.IGH_UndoAction[] actions)
        {
            var name = record.Name;
            record.Actions.AddRange(actions);
            UndoServer.UndoRecords.Insert(0, record);
            UndoServer.UndoNames.Insert(0, name);
            UndoStateChanged?.Invoke(this, new GH_DocUndoEventArgs { Operation = GH_UndoOperation.RecordAdded, Record = record });
        }
        // GH_Canvas.InstantiateNewObject: add the object, then record a single "Add <Name>" action.
        public Grasshopper.Kernel.Undo.GH_UndoRecord AddWithUndo(IGH_DocumentObject obj)
        {
            Add(obj);
            var record = new Grasshopper.Kernel.Undo.GH_UndoRecord { Name = "Add " + obj.Name };
            record.AddAction(new Grasshopper.Kernel.Undo.Actions.GH_AddObjectAction(obj));
            UndoServer.UndoRecords.Insert(0, record);
            UndoServer.UndoNames.Insert(0, record.Name);
            UndoStateChanged?.Invoke(this, new GH_DocUndoEventArgs { Operation = GH_UndoOperation.RecordAdded, Record = record });
            return record;
        }
        // Raise ObjectsAdded without touching Objects, as a host that already holds
        // (or never held) the announced instances would.
        public void Announce(params IGH_DocumentObject[] objects) =>
            ObjectsAdded?.Invoke(this, new GH_DocObjectEventArgs { Objects = objects.ToList() });
        // Swap an instance in place (same id, same count) and announce the new one.
        public void Replace(IGH_DocumentObject existing, IGH_DocumentObject replacement)
        {
            Objects[Objects.IndexOf(existing)] = replacement;
            Announce(replacement);
        }
        // One ObjectsAdded notification for several objects, as for a paste.
        public void AddBatch(params IGH_DocumentObject[] objects)
        {
            Objects.AddRange(objects);
            ObjectsAdded?.Invoke(this, new GH_DocObjectEventArgs { Objects = objects.ToList() });
        }
        public void Delete(IGH_DocumentObject obj)
        {
            Delete(new[] { obj });
        }
        public void Delete(IEnumerable<IGH_DocumentObject> objects)
        {
            var deleted = objects.Where(Objects.Contains).ToList();
            foreach (var obj in deleted)
            {
                Objects.Remove(obj);
                if (obj is GH_Component component) component.RemovedFromDocument(this);
            }
            ObjectsDeleted?.Invoke(this, new GH_DocObjectEventArgs { Objects = deleted });
        }
        public Grasshopper.Kernel.Undo.GH_UndoRecord DeleteWithUndo(string name, params IGH_DocumentObject[] objects)
        {
            var record = new Grasshopper.Kernel.Undo.GH_UndoRecord();
            foreach (var obj in objects) record.AddAction(new Grasshopper.Kernel.Undo.Actions.GH_RemoveObjectAction(obj));
            UndoServer.UndoRecords.Insert(0, record);
            UndoServer.UndoNames.Insert(0, name);
            UndoStateChanged?.Invoke(this, new GH_DocUndoEventArgs { Operation = GH_UndoOperation.RecordAdded, Record = record });
            Delete(objects);
            return record;
        }
    }
}
namespace Grasshopper.Kernel.Undo
{
    public interface IGH_UndoAction
    {
        void Undo(GH_Document document);
        void Redo(GH_Document document);
    }
    public class GH_UndoRecord
    {
        public Guid Guid { get; } = Guid.NewGuid();
        public string Name;
        public List<IGH_UndoAction> Actions = new();
        public void AddAction(IGH_UndoAction action) => Actions.Add(action);
        public void Undo(GH_Document document)
        {
            foreach (var action in Actions.AsEnumerable().Reverse()) action.Undo(document);
        }
        public void Redo(GH_Document document)
        {
            foreach (var action in Actions) action.Redo(document);
        }
    }
}
namespace Grasshopper.Kernel.Undo.Actions
{
    public class GH_AddObjectAction : IGH_UndoAction
    {
        private readonly IGH_DocumentObject obj;
        public GH_AddObjectAction(IGH_DocumentObject obj) { this.obj = obj; }
        public void Undo(GH_Document document) => document.Delete(obj);
        public void Redo(GH_Document document) => document.Add(obj);
    }
    public class GH_RemoveObjectAction : IGH_UndoAction
    {
        private readonly IGH_DocumentObject obj;
        public GH_RemoveObjectAction(IGH_DocumentObject obj) { this.obj = obj; }
        public void Undo(GH_Document document) => document.Add(obj);
        public void Redo(GH_Document document) => document.Delete(obj);
    }
    // Siblings in Grasshopper: neither derives from the other.
    public class GH_PivotAction : LayoutUndo { public GH_PivotAction(IGH_DocumentObject obj) : base(obj) { } }
    public class GH_LayoutAction : LayoutUndo { public GH_LayoutAction(IGH_DocumentObject obj) : base(obj) { } }
    public abstract class LayoutUndo : IGH_UndoAction
    {
        private readonly IGH_DocumentObject obj;
        private PointF pivot;
        protected LayoutUndo(IGH_DocumentObject obj) { this.obj = obj; pivot = obj.Attributes.Pivot; }
        public void Undo(GH_Document document)
        {
            var now = obj.Attributes.Pivot;
            var bounds = obj.Attributes.Bounds;
            bounds.Offset(pivot.X - now.X, pivot.Y - now.Y);
            obj.Attributes.Pivot = pivot;
            obj.Attributes.Bounds = bounds;
            pivot = now;
        }
        public void Redo(GH_Document document) => Undo(document);
    }
    public class GH_GenericObjectAction : IGH_UndoAction
    {
        private readonly GH_Group group;
        private List<Guid> members;
        public GH_GenericObjectAction(GH_Group group)
        {
            this.group = group;
            members = new(group.ObjectIDs);
        }
        public GH_Group Group => group;
        public void Undo(GH_Document document) => Internal_Undo(document);
        protected virtual void Internal_Undo(GH_Document document)
        {
            var current = new List<Guid>(group.ObjectIDs);
            group.ObjectIDs.Clear();
            group.ObjectIDs.AddRange(members);
            members = current;
        }
        public void Redo(GH_Document document) => Undo(document);
    }
}
namespace Grasshopper.Kernel.Special
{
    public class GH_Scribble : Obj
    {
        public GH_Scribble(float x = 0, float y = 0) : base(x, y) { }
    }

    public enum GH_GroupBorder { Box, Blob }

    public class GH_Group : Obj
    {
        private readonly GH_Document document;
        private RectangleF? cachedBounds;
        public List<Guid> ObjectIDs = new();
        public GH_GroupBorder Border = GH_GroupBorder.Box;
        // Stand-in for a Blob outline bulging past its content boxes.
        public (float Left, float Top, float Right, float Bottom) BlobPadding;
        // Keep the outline until ExpireCaches, as Grasshopper does between renders.
        public bool CacheBounds;
        public GH_Group(GH_Document d)
        {
            document = d;
            Attributes.Compute = () =>
            {
                if (CacheBounds && cachedBounds.HasValue) return cachedBounds.Value;
                var boxes = ContentBoxes();
                if (boxes.Count == 0) return RectangleF.Empty;
                var b = boxes.Aggregate(RectangleF.Union);
                var outline = Border == GH_GroupBorder.Blob
                    ? RectangleF.FromLTRB(b.Left - BlobPadding.Left, b.Top - BlobPadding.Top,
                        b.Right + BlobPadding.Right, b.Bottom + BlobPadding.Bottom)
                    : RectangleF.Inflate(b, 10, 10);
                if (CacheBounds) cachedBounds = outline;
                return outline;
            };
        }
        // Mirrors GH_Group.ContentBoxes: a Blob child contributes its own boxes, grown 10 per level.
        public List<RectangleF> ContentBoxes() => ContentBoxes(0).ToList();
        private IEnumerable<RectangleF> ContentBoxes(int inflate)
        {
            foreach (var member in document.Objects.Where(obj => ObjectIDs.Contains(obj.InstanceGuid)))
            {
                if (member is GH_Group { Border: GH_GroupBorder.Blob } child)
                {
                    foreach (var box in child.ContentBoxes(inflate + 10)) yield return box;
                }
                else
                {
                    // Reading Bounds recursively evaluates the entire child outline.
                    var bounds = member.Attributes.Bounds;
                    if (bounds.Width > 0 && bounds.Height > 0)
                        yield return RectangleF.Inflate(bounds, inflate, inflate);
                }
            }
        }
        public void CreateAttributes() { }
        public int CacheExpirations;
        public void ExpireCaches() { CacheExpirations++; cachedBounds = null; }
        public void AddObject(Guid id)
        {
            if (!ObjectIDs.Contains(id)) ObjectIDs.Add(id);
        }
        public void RemoveObject(Guid id) => ObjectIDs.Remove(id);
    }
}
namespace Hopper.CanvasInput
{
    // Native routing is covered separately with real WinForms HWNDs. This
    // membership suite keeps exercising the portable managed callback path.
#if !REAL_WINFORMS
    internal static class CanvasShortcutHook
    {
        internal static bool HasReservedShortcut(Grasshopper.GUI.Canvas.GH_Canvas canvas,
            System.Windows.Forms.Keys key) => false;
        internal static IDisposable Attach(Grasshopper.GUI.Canvas.GH_Canvas canvas,
            System.Windows.Forms.Keys key,
            Func<System.Windows.Forms.Keys, bool> eligible,
            Action<System.Windows.Forms.Keys, bool> dispatch, Action reset) => null;
    }
#endif
}
namespace Rhino
{
    public static class RhinoApp
    {
        public static readonly List<string> Lines = new();
        public static void WriteLine(string s) { Lines.Add(s); }
    }
}

#if !REAL_WINFORMS
namespace System.Drawing
{
    public class Bitmap : IDisposable
    {
        public Bitmap(System.IO.Stream stream) { }
        public Bitmap(Bitmap source) { }
        public void Dispose() { }
    }
}
#endif
namespace Grasshopper.Kernel
{
    public enum GH_DocumentContext { Unknown, None, Open, Close, Loaded, Unloaded, Lock, Unlock }
    public enum GH_ParamAccess { item }
    public enum GH_RuntimeMessageLevel { Remark }
    public interface IGH_DataAccess
    {
        bool GetData<T>(int index, ref T value);
        void SetData(int index, object value);
    }
    public class GH_Component : Obj
    {
        public class GH_InputParamManager
        {
            public readonly List<string> Signature = new();
            public void AddBooleanParameter(string name, string nick, string description, GH_ParamAccess access, bool value) =>
                Signature.Add($"Boolean {name}={value}");
            public void AddNumberParameter(string name, string nick, string description, GH_ParamAccess access, double value) =>
                Signature.Add($"Number {name}={value}");
        }
        public class GH_OutputParamManager
        {
            public readonly List<string> Signature = new();
            public void AddTextParameter(string name, string nick, string description, GH_ParamAccess access) =>
                Signature.Add($"Text {name}");
            public void AddIntegerParameter(string name, string nick, string description, GH_ParamAccess access) =>
                Signature.Add($"Integer {name}");
        }
        public GH_Component(string name, string nick, string description, string category, string subcategory) { }
        private GH_Document document;
        private bool locked;
        public event Action<IGH_DocumentObject, GH_ObjectChangedEventArgs> ObjectChanged;
        public bool Locked
        {
            get => locked;
            set
            {
                if (locked == value) return;
                locked = value;
                ObjectChanged?.Invoke(this, new GH_ObjectChangedEventArgs { Type = GH_ObjectEventType.Enabled });
            }
        }
        public int RefreshCount;
        public Exception ExpireError;
        public string Message { get; set; } = string.Empty;
        public List<string> RuntimeMessages = new();
        public void ClearRuntimeMessages() => RuntimeMessages.Clear();
        public void AddRuntimeMessage(GH_RuntimeMessageLevel level, string message) => RuntimeMessages.Add(message);
        public void ExpireSolution(bool recompute)
        {
            if (ExpireError != null) throw ExpireError;
            RefreshCount++;
        }
        public GH_Document OnPingDocument() => document;
        public virtual void AddedToDocument(GH_Document value) { document = value; }
        public virtual void RemovedFromDocument(GH_Document value) { document = null; }
        public virtual void DocumentContextChanged(GH_Document value, GH_DocumentContext context) { }
        protected virtual void RegisterInputParams(GH_InputParamManager manager) { }
        protected virtual void RegisterOutputParams(GH_OutputParamManager manager) { }
        public List<string> InputSignature() { var manager = new GH_InputParamManager(); RegisterInputParams(manager); return manager.Signature; }
        public List<string> OutputSignature() { var manager = new GH_OutputParamManager(); RegisterOutputParams(manager); return manager.Signature; }
        protected virtual void SolveInstance(IGH_DataAccess data) { }
        protected virtual Bitmap Icon => null;
        public void Solve(IGH_DataAccess data) { ClearRuntimeMessages(); SolveInstance(data); }
    }
    public class DataAccess : IGH_DataAccess
    {
        public bool Enabled = true, Refresh, Debug;
        public double ExitScale = 1;
        public readonly Dictionary<int, object> Outputs = new();
        public bool GetData<T>(int index, ref T value)
        {
            object input = index == 0 ? Enabled : index == 1 ? ExitScale : index == 2 ? Refresh : Debug;
            value = (T)input;
            return true;
        }
        public void SetData(int index, object value) { Outputs[index] = value; }
    }
}
