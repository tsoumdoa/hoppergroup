using System;
using System.Drawing;
using Grasshopper.Kernel;

namespace HopperGroup
{
    public class HopperGroupComponent : GH_Component
    {
        private readonly GroupMembershipManager _manager = new GroupMembershipManager();
        private bool _enabled = true;
        private bool _debug;
        private bool _lastRefresh;
        private double _exitScale = GroupPlacementGeometry.DefaultExitScale;
        private GH_Document _sessionDocument;
        private bool _contextUnloaded;
        private bool _active;
        private bool _inactive;
        private bool _refreshingOutputs;
        private bool _outputRefreshPending;
        private int _outputRefreshVersion;
        private Tuple<string, int, int, string> _lastOutputValues;

        internal bool SessionEligible => _enabled && !Locked && !_contextUnloaded;
        internal GroupMembershipManager Manager => _manager;

        public HopperGroupComponent()
            : base(
                "Hopper Group",
                "HopperGroup",
                "New objects stay independent. Drag an object and release its center inside a group to join it. Select one group plus objects and tap G twice to add them immediately. Otherwise, select objects, tap G twice, then click inside a destination group. Esc cancels.",
                "Params",
                "Util")
        {
            ObjectChanged += OnComponentChanged;
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddBooleanParameter("Enabled", "Enabled", "Enable automatic group membership updates.", GH_ParamAccess.item, true);
            pManager.AddNumberParameter("Exit Scale", "Exit", "Scales the exit buffer: 1.5 times object size, clamped to 40–120 canvas units before scaling. Zero means no buffer. Clamped to 0–1000; an invalid number uses 1.", GH_ParamAccess.item, _exitScale);
            pManager.AddBooleanParameter("Refresh", "Refresh", "Process pending moves, unplaced objects and manual membership edits. Keeps new objects independent on an unchanged layout and skips [lock] groups. Ctrl+Z undoes changes.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Debug", "Debug", "Enable debug logging.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Status", "Status", "Current HopperGroup status.", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Groups", "Groups", "Number of groups being tracked", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Changes", "Changes", "Number of membership changes from the last operation.", GH_ParamAccess.item);
            pManager.AddTextParameter("Log", "Log", "Debug log messages.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var enabled = _enabled;
            var exitScale = _exitScale;
            var refresh = false;
            var debug = _debug;

            DA.GetData(0, ref enabled);
            DA.GetData(1, ref exitScale);
            DA.GetData(2, ref refresh);
            DA.GetData(3, ref debug);

            _enabled = enabled;
            _exitScale = GroupPlacementGeometry.NormalizeExitScale(exitScale);
            _debug = debug;

            var doc = OnPingDocument();
            if (doc == null)
            {
                DA.SetData(0, "No document");
                DA.SetData(1, 0);
                DA.SetData(2, 0);
                DA.SetData(3, string.Empty);
                return;
            }

            ConfigureSession(doc);

            if (_active && refresh && !_lastRefresh)
            {
                _manager.RefreshAllObjects();
            }

            _lastRefresh = refresh;

            if (_inactive)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Inactive: another HopperGroup component controls this document");
            DA.SetData(0, OutputStatus);
            DA.SetData(1, _active ? _manager.GroupCount : 0);
            DA.SetData(2, _active ? _manager.LastChangeCount : 0);
            DA.SetData(3, _manager.DebugLog);
            _lastOutputValues = CaptureOutputValues();
        }

        public override void AddedToDocument(GH_Document document)
        {
            base.AddedToDocument(document);
            _manager.Guard("AddedToDocument", () =>
            {
                _contextUnloaded = false;
                ConfigureSession(document);
            });
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _manager.Guard("RemovedFromDocument", () =>
            {
                if (_sessionDocument != null) DocumentSessionRegistry.Remove(this, _sessionDocument);
                ReleaseSession();
            });
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            base.DocumentContextChanged(document, context);
            _manager.Guard("DocumentContextChanged", () =>
            {
                if (context == GH_DocumentContext.Unloaded || context == GH_DocumentContext.Close)
                {
                    _contextUnloaded = true;
                    DocumentSessionRegistry.Close(document);
                    ReleaseSession();
                }
                else if (context == GH_DocumentContext.Open)
                {
                    _manager.CaptureOpenedLayout();
                }
                else if (context == GH_DocumentContext.Loaded)
                {
                    _contextUnloaded = false;
                    ConfigureSession(document);
                }
            });
        }

        // Grasshopper does not solve a locked component, so its own Disable command
        // must stop the event handlers without waiting for SolveInstance. This is the
        // only Enabled-event path: the registry decides ownership and the manager follows.
        private void OnComponentChanged(IGH_DocumentObject sender, GH_ObjectChangedEventArgs e) =>
            _manager.Guard("Component.ObjectChanged", () =>
            {
                if (e.Type == GH_ObjectEventType.Enabled && _sessionDocument != null)
                    ConfigureSession(_sessionDocument);
            });

        private void ConfigureSession(GH_Document document)
        {
            if (_contextUnloaded) return;
            if (_sessionDocument != null && !ReferenceEquals(_sessionDocument, document))
                DocumentSessionRegistry.Remove(this, _sessionDocument);
            _contextUnloaded = false;
            _sessionDocument = document;
            DocumentSessionRegistry.Configure(this, document);
        }

        internal void ApplySession(GH_Document document, bool active, bool anotherOwner)
        {
            var inactive = SessionEligible && !active && anotherOwner;
            var changed = _active != active || _inactive != inactive;
            _active = active;
            _inactive = inactive;
            if (active) _manager.Configure(this, document, true, (float)_exitScale, _debug);
            else _manager.Dispose();
            if (changed)
            {
                ClearRuntimeMessages();
                if (inactive)
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Inactive: another HopperGroup component controls this document");
                ScheduleOutputRefresh();
            }
        }

        internal void ReleaseSession()
        {
            _outputRefreshVersion++;
            _outputRefreshPending = false;
            _lastOutputValues = null;
            _sessionDocument = null;
            _contextUnloaded = true;
            _active = false;
            _inactive = false;
            _manager.Dispose();
            ClearRuntimeMessages();
        }

        internal void UpdateShortcutPrompt()
        {
            var prompt = _manager.ShortcutPrompt;
            if (Message == prompt) return;
            Message = prompt;
            Grasshopper.Instances.InvalidateCanvas();
        }

        internal void ScheduleOutputRefresh()
        {
            try
            {
                UpdateShortcutPrompt();
                var document = OnPingDocument();
                if (document == null || Locked || _contextUnloaded || _refreshingOutputs) return;
                if (_outputRefreshPending || Equals(_lastOutputValues, CaptureOutputValues())) return;
                _outputRefreshPending = true;
                var version = _outputRefreshVersion;
                document.ScheduleSolution(1, scheduledDocument =>
                {
                    if (version != _outputRefreshVersion) return;
                    _refreshingOutputs = true;
                    try
                    {
                        _manager.Guard("Scheduled output refresh", () =>
                        {
                            if (!Locked && !_contextUnloaded && ReferenceEquals(scheduledDocument, OnPingDocument())
                                && !Equals(_lastOutputValues, CaptureOutputValues()))
                            {
                                ExpireSolution(false);
                                _lastOutputValues = CaptureOutputValues();
                            }
                        });
                    }
                    finally { _refreshingOutputs = false; _outputRefreshPending = false; }
                });
            }
            catch (Exception error)
            {
                _outputRefreshPending = false;
                _manager.ReportError("ScheduleOutputRefresh", error);
            }
        }

        private string OutputStatus => _inactive ? "Inactive (another HopperGroup is active)"
            : _active ? _manager.Status : "Off";

        private Tuple<string, int, int, string> CaptureOutputValues() => Tuple.Create(OutputStatus,
            _active ? _manager.GroupCount : 0, _active ? _manager.LastChangeCount : 0, _manager.DebugLog);

        protected override Bitmap Icon
        {
            get
            {
                using (var stream = typeof(HopperGroupComponent).Assembly.GetManifestResourceStream("HopperGroup.icon.png"))
                {
                    if (stream == null) return null;
                    // Detach the returned bitmap from the resource stream's lifetime.
                    using (var bitmap = new Bitmap(stream)) return new Bitmap(bitmap);
                }
            }
        }

        public override Guid ComponentGuid => new Guid("2D21CCAF-7D8F-4CC7-8B84-679016530E17");
    }
}
