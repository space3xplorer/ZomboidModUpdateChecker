using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Zomboid Mod Update Checker")]
[assembly: AssemblyProduct("Zomboid Mod Update Checker")]
[assembly: AssemblyDescription("Lightweight in-memory Project Zomboid Build 42 Workshop mod update checker")]
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace ZomboidModUpdateChecker
{
    internal static class Program
    {
        private const string AppName = "Zomboid Mod Update Checker";
        private static readonly string AppVersion = GetAppVersion();

        private static string GetAppVersion()
        {
            try
            {
                Version v = typeof(Program).Assembly.GetName().Version;
                if (v != null) return v.ToString(3);
            }
            catch (Exception) { }
            return "0.0.0";
        }
        private const string PzAppId = "108600";
        private const ulong OfficialZombieBuddyWorkshopId = 3619862853UL;
        private const string AcfFileName = "appworkshop_108600.acf";
        private const string SteamDetailsUrl = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";
        private const int DebounceMs = 500;
        private const int SteamBatchSize = 100;
        private const int SteamCooldownSeconds = 60;
        private const int SteamRateLimitBackoffSeconds = 300;
        private const int SteamBatchDelayMs = 250;
        private const long MaxAcfBytes = 32L * 1024L * 1024L;
        private const long MaxModInfoBytes = 256L * 1024L;
        private const string SteamChangelogUrlPrefix = "https://steamcommunity.com/sharedfiles/filedetails/changelog/";
        private const string ChangelogLinkText = "[Show Changelog]";
        private const string ChangelogLinkSuffix = "  " + ChangelogLinkText;
        private const string OpenFolderLinkText = "[Open Local Folder]";
        private const string OpenFolderLinkSuffix = "  " + OpenFolderLinkText;
        private const string ModActionLinksSuffix = ChangelogLinkSuffix + OpenFolderLinkSuffix;
        private const int MaxJsonChars = 16 * 1024 * 1024;
        private const int MaxHistoryChars = 512 * 1024;
        private const string ShowEventName = @"Local\ZomboidModUpdateChecker_ShowEvent";
        private const int ASFW_ANY = -1;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        private static string ConfigureTls()
        {
            const SecurityProtocolType systemDefault = (SecurityProtocolType)0;
            const SecurityProtocolType tls12 = (SecurityProtocolType)3072;

            // Opt standalone csc.exe builds out of .NET 4.0 TLS compatibility defaults
            try
            {
                AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
                AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
                AppContext.SetSwitch("Switch.System.Drawing.DontSupportPngFramesInIcons", false);
            }
            catch (Exception) { }

            try
            {
                ServicePointManager.SecurityProtocol = systemDefault;
                return "OS Default (Windows Schannel)";
            }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }

            try
            {
                ServicePointManager.SecurityProtocol = tls12;
                return "TLS 1.2 (fallback)";
            }
            catch (Exception)
            {
                return "System Default TLS";
            }
        }

        private static Icon LoadEmbeddedIcon()
        {
            try
            {
                using (Stream s = typeof(Program).Assembly.GetManifestResourceStream("ZomboidModUpdateChecker.app.ico"))
                {
                    if (s != null) return new Icon(s);
                }
            }
            catch (Exception) { }
            return null;
        }

        private static bool IsBidiControl(char c)
        {
            return (c >= '\u202A' && c <= '\u202E') ||
                   (c >= '\u2066' && c <= '\u2069') ||
                   c == '\u200E' || c == '\u200F' || c == '\u061C';
        }

        private static string SanitizeDisplayText(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return s;
            StringBuilder sb = new StringBuilder(Math.Min(s.Length, maxLen));
            for (int i = 0; i < s.Length && sb.Length < maxLen; i++)
            {
                char c = s[i];
                if (IsBidiControl(c))
                {
                    continue;
                }
                if (c < ' ' || c == (char)0x7F)
                {
                    sb.Append(' ');
                }
                else
                {
                    sb.Append(c);
                }
            }
            if (sb.Length > 0 && char.IsHighSurrogate(sb[sb.Length - 1]))
            {
                sb.Length--;
            }
            return sb.ToString().Trim();
        }

        private static string TruncateSafe(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || maxLen <= 0) return string.Empty;
            if (s.Length <= maxLen) return s;
            int len = maxLen;
            if (char.IsHighSurrogate(s[len - 1])) len--;
            return s.Substring(0, len);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            SetProcessDPIAware();
            string tlsDescription = ConfigureTls();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string cliArg = (args != null && args.Length > 0) ? args[0] : null;
            string workshopDir;
            string acfPath;
            string contentDir;

            if (!SteamLocator.DetectPzPaths(cliArg, out workshopDir, out acfPath, out contentDir))
            {
                MessageBox.Show(
                    "Could not locate Project Zomboid's Steam Workshop folder (AppID 108600).\n\n" +
                    "You can pass your SteamLibrary path as an argument, e.g.:\n" +
                    "\"Zomboid Mod Update Checker.exe\" \"D:\\SteamLibrary\"",
                    AppName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
                return;
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, @"Local\ZomboidModUpdateChecker_Singleton", out createdNew))
            {
                if (!createdNew)
                {
                    SignalExistingInstance();
                    return;
                }

                EventWaitHandle showEvent = null;
                try
                {
                    bool evCreated;
                    showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out evCreated);
                    if (!evCreated)
                    {
                        showEvent.Reset();
                    }
                }
                catch (Exception)
                {
                    if (showEvent != null)
                    {
                        try { showEvent.Dispose(); } catch (Exception) { }
                        showEvent = null;
                    }
                }

                try
                {
                    using (CheckerContext context = new CheckerContext(workshopDir, acfPath, contentDir, tlsDescription, showEvent))
                    {
                        Application.Run(context);
                    }
                }
                finally
                {
                    if (showEvent != null)
                    {
                        showEvent.Dispose();
                    }
                }

                GC.KeepAlive(mutex);
            }
        }

        private static void SignalExistingInstance()
        {
            try
            {
                AllowSetForegroundWindow(ASFW_ANY);
            }
            catch (Exception) { }
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName))
                {
                    ev.Set();
                }
            }
            catch (Exception) { }
        }

        private enum ViewerTab
        {
            History = 0,
            RecentDisk = 1,
            PendingSteam = 2
        }

        private enum ModRiskKind
        {
            None = 0,
            JavaFjl = 2,
            JavaZombieBuddy = 3,
            JavaFramework = 4,
            WarnRequiresFjlNoJar = 5,
            WarnRequiresZbNoJar = 6,
            WarnUndeclaredBinary = 7,
            WarnScanLimitReached = 8,
            WarnReparsePoint = 9,
            WarnNativeBinary = 10,
            WarnSuspiciousJarPath = 11,
            WarnModInfoTooLarge = 12,
            WarnUnreadablePath = 13
        }

        private sealed class SubModInfo
        {
            public string Name;
            public ModRiskKind Kind;
            public string FlagNote;
            public string LoaderSig;
        }

        private sealed class WorkshopMeta
        {
            public string DisplayName;
            public string Tag;
            public List<SubModInfo> SubMods;
            public ModRiskKind MaxKind;
            public string FlagNote;
            public string LoaderSig;
        }

        private sealed class ModEntry
        {
            public ulong Id;
            public ulong Manifest;
            public ulong TimeUpdated;
        }

        private sealed class ChangedMod
        {
            public ulong Id;
            public bool IsNew;
            public WorkshopMeta Meta;
            public bool RiskEscalated;
            public bool LoaderConfigChanged;
            public ModRiskKind OldKind;
        }

        private sealed class RecentDiskMod
        {
            public ulong Id;
            public ulong TimeUpdated;
            public WorkshopMeta Meta;
            public string DisplayName;
        }

        private sealed class SteamWorkshopItem
        {
            public ulong Id;
            public long Result;
            public ulong TimeUpdated;
            public string Title;
        }

        private sealed class PendingSteamEntry
        {
            public ulong Id;
            public ulong LocalTimeUpdated;
            public ulong RemoteTimeUpdated;
            public WorkshopMeta Meta;
            public string TitleOverride;
        }

        private sealed class CheckerContext : ApplicationContext
        {
            private readonly string _workshopDir;
            private readonly string _acfPath;
            private readonly string _contentDir;
            private readonly string _tlsDescription;
            private readonly object _debounceLock = new object();
            private readonly Control _uiInvoker;
            private readonly System.Threading.Timer _debounceTimer;
            private FileSystemWatcher _watcher;
            private readonly EventWaitHandle _showEvent;
            private readonly ManualResetEvent _stopWaitEvent;
            private readonly Thread _wakeThread;
            private readonly Icon _appIcon;
            private readonly Icon _trayAppIcon;
            private readonly NotifyIcon _trayIcon;
            private readonly ContextMenuStrip _menu;
            private readonly Font _baseFont;
            private readonly Font _menuBoldFont;
            private readonly ToolStripMenuItem _statusItem;
            private readonly ToolStripMenuItem _viewHistoryItem;
            private readonly ToolStripMenuItem _viewRecentItem;
            private readonly ToolStripMenuItem _checkPendingItem;

            private Dictionary<ulong, ModEntry> _mods = new Dictionary<ulong, ModEntry>();
            private readonly Dictionary<ulong, WorkshopMeta> _metaCache = new Dictionary<ulong, WorkshopMeta>();
            private readonly Dictionary<ulong, string> _steamTitleCache = new Dictionary<ulong, string>();
            private string _negotiatedTlsLabel;

            private string _historyText = string.Empty;
            private int _totalLogged;
            private ViewerTab _activeTab = ViewerTab.History;

            private bool _pendingCheckInFlight;
            private bool _localScanInFlight;
            private string _pendingProgressText;
            private string _cachedPendingText;
            private Dictionary<ulong, SteamWorkshopItem> _lastRemoteItems;
            private Dictionary<ulong, bool> _lastCheckedIds;
            private Dictionary<ulong, bool> _lastInitialPendingIds;
            private DateTime _lastSnapshotLocal = DateTime.MinValue;
            private DateTime _lastSnapshotUtc = DateTime.MinValue;
            private DateTime _lastLocalPendingSyncLocal = DateTime.MinValue;
            private string _lastPendingTls;
            private string _lastPendingBody;
            private DateTime _lastPendingCheckUtc = DateTime.MinValue;
            private DateTime _steamBackoffUntilUtc = DateTime.MinValue;

            private ViewerForm _viewerForm;
            private bool _waitingForInitialBaseline;
            private volatile bool _disposed;

            public CheckerContext(string workshopDir, string acfPath, string contentDir, string tlsDescription, EventWaitHandle showEvent)
            {
                _workshopDir = workshopDir;
                _acfPath = acfPath;
                _contentDir = contentDir;
                _tlsDescription = tlsDescription;

                _uiInvoker = new Control();
                IntPtr unusedHandle = _uiInvoker.Handle;
                if (unusedHandle == IntPtr.Zero) { }

                _showEvent = showEvent;

                Dictionary<ulong, ModEntry> initial;
                bool acfExistsAtLaunch = File.Exists(_acfPath);
                if (AcfParser.TryParseInstalled(_acfPath, MaxAcfBytes, out initial))
                {
                    _mods = initial;
                }
                else if (acfExistsAtLaunch)
                {
                    // Existing ACF was locked/mid-write at launch; seed silently on first readable parse
                    _waitingForInitialBaseline = true;
                }

                _baseFont = SystemFonts.MessageBoxFont;
                _menuBoldFont = new Font(_baseFont, FontStyle.Bold);

                _statusItem = new ToolStripMenuItem();
                _statusItem.Enabled = false;

                _viewHistoryItem = new ToolStripMenuItem("View Update History", null, OnOpenHistoryTab);
                _viewHistoryItem.Font = _menuBoldFont;

                _viewRecentItem = new ToolStripMenuItem("Recent Updates on Disk (Offline)", null, OnOpenRecentTab);
                _checkPendingItem = new ToolStripMenuItem("Check Pending Updates (Steam)", null, OnOpenPendingTab);

                ToolStripMenuItem testItem = new ToolStripMenuItem("Test Notification", null, OnTestToast);
                ToolStripMenuItem openDirItem = new ToolStripMenuItem("Open Workshop Folder", null, OnOpenWorkshopFolder);
                ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit", null, OnExitClick);

                _menu = new ContextMenuStrip();
                _menu.ShowImageMargin = false;
                _menu.Font = _baseFont;
                _menu.Opening += OnMenuOpening;
                _menu.Items.Add(_statusItem);
                _menu.Items.Add(new ToolStripSeparator());
                _menu.Items.Add(_viewHistoryItem);
                _menu.Items.Add(_viewRecentItem);
                _menu.Items.Add(_checkPendingItem);
                _menu.Items.Add(new ToolStripSeparator());
                _menu.Items.Add(testItem);
                _menu.Items.Add(openDirItem);
                _menu.Items.Add(new ToolStripSeparator());
                _menu.Items.Add(exitItem);

                _appIcon = LoadEmbeddedIcon();
                if (_appIcon != null)
                {
                    try
                    {
                        _trayAppIcon = new Icon(_appIcon, SystemInformation.SmallIconSize);
                    }
                    catch (Exception)
                    {
                        _trayAppIcon = _appIcon;
                    }
                }

                _trayIcon = new NotifyIcon();
                _trayIcon.Icon = _trayAppIcon ?? SystemIcons.Information;
                _trayIcon.ContextMenuStrip = _menu;
                _trayIcon.DoubleClick += OnOpenHistoryTab;
                _trayIcon.BalloonTipClicked += OnOpenHistoryTab;
                UpdateTrayTooltip();
                _trayIcon.Visible = true;

                _debounceTimer = new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

                FileSystemWatcher watcher = null;
                try
                {
                    watcher = new FileSystemWatcher();
                    watcher.Path = _workshopDir;
                    watcher.Filter = AcfFileName;
                    watcher.IncludeSubdirectories = false;
                    watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite;
                    watcher.Changed += OnWatcherFileEvent;
                    watcher.Created += OnWatcherFileEvent;
                    watcher.Renamed += OnWatcherRenamedEvent;
                    watcher.Error += OnWatcherError;
                    watcher.EnableRaisingEvents = true;
                    _watcher = watcher;
                }
                catch (Exception)
                {
                    if (watcher != null)
                    {
                        try { watcher.Dispose(); } catch (Exception) { }
                    }
                    _watcher = null;
                }

                if (_showEvent != null)
                {
                    _stopWaitEvent = new ManualResetEvent(false);
                    _wakeThread = new Thread(RunWakeListener);
                    _wakeThread.IsBackground = true;
                    _wakeThread.Start();
                }

                StartPendingSteamCheck();
                OpenViewerAtTab(ViewerTab.RecentDisk, false);
            }

            private void RunWakeListener()
            {
                WaitHandle[] handles = new WaitHandle[] { _stopWaitEvent, _showEvent };
                while (!_disposed)
                {
                    int idx;
                    try
                    {
                        idx = WaitHandle.WaitAny(handles);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (AbandonedMutexException)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    if (idx == 0 || _disposed)
                    {
                        return;
                    }

                    if (idx == 1)
                    {
                        PostUiUpdate(delegate
                        {
                            OpenViewerAtTab(_activeTab, false);
                        });
                    }
                }
            }

            private void OnWatcherFileEvent(object sender, FileSystemEventArgs e)
            {
                if (string.Equals(e.Name, AcfFileName, StringComparison.OrdinalIgnoreCase))
                {
                    ScheduleDebounce();
                }
            }

            private void OnWatcherRenamedEvent(object sender, RenamedEventArgs e)
            {
                if (string.Equals(e.Name, AcfFileName, StringComparison.OrdinalIgnoreCase))
                {
                    ScheduleDebounce();
                }
            }

            private void OnWatcherError(object sender, ErrorEventArgs e)
            {
                ScheduleDebounce();
            }

            private void ScheduleDebounce()
            {
                lock (_debounceLock)
                {
                    if (_disposed) return;
                    _debounceTimer.Change(DebounceMs, Timeout.Infinite);
                }
            }

            private void OnDebounceElapsed(object state)
            {
                if (_disposed || _uiInvoker.IsDisposed || !_uiInvoker.IsHandleCreated) return;
                try
                {
                    _uiInvoker.BeginInvoke((MethodInvoker)delegate
                    {
                        if (!_disposed)
                        {
                            CheckForLocalUpdates();
                        }
                    });
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }

            private static int GetRiskTier(ModRiskKind k)
            { if (k == ModRiskKind.None) return 0; return k >= ModRiskKind.WarnRequiresFjlNoJar ? 2 : 1; }

            private static string PlainRiskLabel(ModRiskKind k, string flagNote)
            { return B42ModInfoResolver.FormatSubModTag(k, flagNote).Replace("[", string.Empty).Replace("]", string.Empty); }

            private WorkshopMeta ResolveMetaCached(ulong wid, bool forceRefresh)
            {
                WorkshopMeta cached;
                if (!forceRefresh && _metaCache.TryGetValue(wid, out cached))
                {
                    return cached;
                }
                WorkshopMeta resolved = B42ModInfoResolver.ResolveWorkshopMeta(_contentDir, wid);
                _metaCache[wid] = resolved;
                return resolved;
            }

            private string FormatDisplayName(ulong wid, WorkshopMeta meta)
            {
                string steamTitle;
                if (_steamTitleCache.TryGetValue(wid, out steamTitle) && !string.IsNullOrEmpty(steamTitle))
                {
                    return string.IsNullOrEmpty(meta.Tag) ? steamTitle : (steamTitle + meta.Tag);
                }
                return meta.DisplayName;
            }

            private static void PruneInactiveKeys<T>(Dictionary<ulong, T> dict, Dictionary<ulong, ModEntry> active)
            {
                List<ulong> stale = null;
                foreach (ulong id in dict.Keys)
                {
                    if (!active.ContainsKey(id))
                    {
                        if (stale == null) stale = new List<ulong>();
                        stale.Add(id);
                    }
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++) dict.Remove(stale[i]);
                }
            }

            private void ClearPendingSnapshot()
            {
                _lastRemoteItems = null;
                _lastCheckedIds = null;
                _lastInitialPendingIds = null;
                _lastSnapshotLocal = DateTime.MinValue;
                _lastSnapshotUtc = DateTime.MinValue;
                _lastLocalPendingSyncLocal = DateTime.MinValue;
                _lastPendingTls = null;
                _lastPendingBody = null;
            }

            private void PruneRemovedCaches(Dictionary<ulong, ModEntry> active)
            {
                PruneInactiveKeys(_metaCache, active);
                PruneInactiveKeys(_steamTitleCache, active);
                if (_lastRemoteItems != null) PruneInactiveKeys(_lastRemoteItems, active);
                if (_lastCheckedIds != null) PruneInactiveKeys(_lastCheckedIds, active);
                if (_lastInitialPendingIds != null) PruneInactiveKeys(_lastInitialPendingIds, active);
            }

            private static void AppendSubModLines(StringBuilder sb, WorkshopMeta meta, string indent)
            {
                if (meta == null || meta.SubMods == null || meta.SubMods.Count <= 1) return;
                for (int i = 0; i < meta.SubMods.Count; i++)
                {
                    SubModInfo sm = meta.SubMods[i];
                    sb.Append(indent).Append(sm.Name)
                      .Append(" ").Append(B42ModInfoResolver.FormatSubModTag(sm.Kind, sm.FlagNote))
                      .Append("\r\n");
                }
            }

            private void CheckForLocalUpdates()
            {
                Dictionary<ulong, ModEntry> next;
                if (!AcfParser.TryParseInstalled(_acfPath, MaxAcfBytes, out next))
                {
                    return;
                }

                if (_waitingForInitialBaseline)
                {
                    _waitingForInitialBaseline = false;
                    _mods = next;
                    PruneRemovedCaches(_mods);
                    bool pendingSynced = RebuildPendingReportFromCache(false, true);
                    UpdateTrayTooltip();
                    if (_activeTab == ViewerTab.RecentDisk || (pendingSynced && _activeTab == ViewerTab.PendingSteam))
                    {
                        RefreshViewerIfOpen();
                    }
                    return;
                }

                List<ChangedMod> changed = new List<ChangedMod>();
                int updatedCount = 0;
                int installedCount = 0;

                foreach (KeyValuePair<ulong, ModEntry> kvp in next)
                {
                    ModEntry cur = kvp.Value;
                    ModEntry old;
                    bool existed = _mods.TryGetValue(cur.Id, out old);
                    bool isNew = !existed;
                    bool isUpdated = existed && (cur.Manifest != old.Manifest || cur.TimeUpdated != old.TimeUpdated);

                    if (isNew || isUpdated)
                    {
                        WorkshopMeta prevMeta = null;
                        if (!isNew) _metaCache.TryGetValue(cur.Id, out prevMeta);
                        ChangedMod cm = new ChangedMod();
                        cm.Id = cur.Id;
                        cm.IsNew = isNew;
                        cm.Meta = ResolveMetaCached(cur.Id, true);
                        if (!isNew && prevMeta != null)
                        {
                            if (GetRiskTier(cm.Meta.MaxKind) > GetRiskTier(prevMeta.MaxKind))
                            { cm.RiskEscalated = true; cm.OldKind = prevMeta.MaxKind; }
                            else if (!string.IsNullOrEmpty(cm.Meta.LoaderSig) &&
                                     !string.Equals(prevMeta.LoaderSig ?? string.Empty, cm.Meta.LoaderSig, StringComparison.Ordinal))
                            { cm.LoaderConfigChanged = true; }
                        }
                        changed.Add(cm);

                        if (isNew) installedCount++;
                        else updatedCount++;
                    }
                }

                bool countChanged = next.Count != _mods.Count;
                _mods = next;
                PruneRemovedCaches(_mods);

                bool pendingUpdated = false;
                if (changed.Count > 0 || countChanged)
                {
                    pendingUpdated = RebuildPendingReportFromCache(false, true);
                }

                if (countChanged)
                {
                    UpdateTrayTooltip();
                }

                if (changed.Count == 0)
                {
                    if ((countChanged && _activeTab == ViewerTab.RecentDisk) ||
                        (pendingUpdated && _activeTab == ViewerTab.PendingSteam))
                    {
                        RefreshViewerIfOpen();
                    }
                    return;
                }

                changed.Sort(delegate(ChangedMod a, ChangedMod b)
                {
                    int cmp = string.Compare(FormatDisplayName(a.Id, a.Meta), FormatDisplayName(b.Id, b.Meta), StringComparison.OrdinalIgnoreCase);
                    if (cmp != 0) return cmp;
                    return a.Id.CompareTo(b.Id);
                });

                PrependBatchToHistory(changed, updatedCount, installedCount);

                int escalatedCount = 0; int warnNewCount = 0;
                for (int i = 0; i < changed.Count; i++)
                {
                    if (changed[i].RiskEscalated || changed[i].LoaderConfigChanged) escalatedCount++;
                    else if (changed[i].IsNew && changed[i].Meta.MaxKind >= ModRiskKind.WarnRequiresFjlNoJar) warnNewCount++;
                }
                ToolTipIcon tipIcon = (escalatedCount > 0 || warnNewCount > 0) ? ToolTipIcon.Warning : ToolTipIcon.Info;
                if (changed.Count == 1)
                {
                    ChangedMod single = changed[0];
                    string disp = FormatDisplayName(single.Id, single.Meta);
                    if (single.RiskEscalated)
                        ShowToast(AppName + ": Mod Type Changed", disp + " changed from " + PlainRiskLabel(single.OldKind, null) + " to " + PlainRiskLabel(single.Meta.MaxKind, single.Meta.FlagNote) + ".", ToolTipIcon.Warning);
                    else if (single.LoaderConfigChanged)
                        ShowToast(AppName + ": Loader Config Changed", disp + " updated Java/loader entries in mod.info.", ToolTipIcon.Warning);
                    else if (single.IsNew && warnNewCount > 0)
                        ShowToast(AppName + ": Mod Installed (Review)", disp + " installed. Check the flagged file(s) before launching.", ToolTipIcon.Warning);
                    else if (single.IsNew)
                        ShowToast(AppName + ": Mod Installed", disp + " has been installed.", ToolTipIcon.Info);
                    else
                        ShowToast(AppName + ": Mod Updated", disp + " has been updated.", ToolTipIcon.Info);
                }
                else
                {
                    const string suffixHint = " (click to view list)";
                    StringBuilder body = new StringBuilder();
                    int shownCount = 0, reserveTail = 32 + suffixHint.Length;
                    for (int i = 0; i < changed.Count; i++)
                    {
                        string name = FormatDisplayName(changed[i].Id, changed[i].Meta);
                        int addLen = name.Length + (i > 0 ? 2 : 0);
                        if (i == 0 || body.Length + addLen + reserveTail < 255) { if (i > 0) body.Append(", "); body.Append(name); shownCount++; }
                        else break;
                    }
                    if (changed.Count > shownCount) body.Append(", +").Append(changed.Count - shownCount).Append(" more");
                    body.Append(suffixHint);
                    string actionLabel = (updatedCount > 0 && installedCount > 0) ? " Mods Updated/Installed" : (installedCount > 0 ? " Mods Installed" : " Mods Updated");
                    string alertTail = escalatedCount > 0 ? (" (" + escalatedCount + " type change)") : (warnNewCount > 0 ? (" (" + warnNewCount + " to review)") : string.Empty);
                    ShowToast(AppName + ": " + changed.Count + actionLabel + alertTail, body.ToString(), tipIcon);
                }
            }

            private void PrependBatchToHistory(List<ChangedMod> changed, int updatedCount, int installedCount)
            {
                string actionHeader;
                if (updatedCount > 0 && installedCount > 0)
                {
                    actionHeader = changed.Count == 1 ? " Mod Updated/Installed ===" : " Mods Updated/Installed ===";
                }
                else if (installedCount > 0)
                {
                    actionHeader = changed.Count == 1 ? " Mod Installed ===" : " Mods Installed ===";
                }
                else
                {
                    actionHeader = changed.Count == 1 ? " Mod Updated ===" : " Mods Updated ===";
                }

                StringBuilder batch = new StringBuilder();
                batch.Append("=== [").Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ")
                     .Append(changed.Count).Append(actionHeader).Append("\r\n");

                for (int i = 0; i < changed.Count; i++)
                {
                    ChangedMod cm = changed[i];
                    batch.Append("  ").Append(i + 1)
                         .Append(cm.IsNew ? ". [Installed] " : ". [Updated]   ")
                         .Append(FormatDisplayName(cm.Id, cm.Meta))
                         .Append(" (ID: ").Append(cm.Id).Append(")").Append(ModActionLinksSuffix).Append("\r\n");
                    if (cm.RiskEscalated)
                        batch.Append("       - [ALERT: Mod type changed from ").Append(PlainRiskLabel(cm.OldKind, null)).Append(" to ").Append(PlainRiskLabel(cm.Meta.MaxKind, cm.Meta.FlagNote)).Append("]\r\n");
                    else if (cm.LoaderConfigChanged)
                        batch.Append("       - [ALERT: Java/loader entries changed in mod.info]\r\n");
                    AppendSubModLines(batch, cm.Meta, "       - ");
                }
                batch.Append("\r\n");

                if (!string.IsNullOrEmpty(_historyText) && batch.Length < MaxHistoryChars)
                {
                    int allow = MaxHistoryChars - batch.Length;
                    if (_historyText.Length <= allow)
                    {
                        batch.Append(_historyText);
                    }
                    else
                    {
                        int cut = allow;
                        while (cut > 0 && _historyText[cut - 1] != '\n') cut--;
                        if (cut > 0) batch.Append(_historyText, 0, cut);
                    }
                }

                _historyText = batch.ToString();
                _totalLogged += changed.Count;
                RefreshViewerIfOpen();
            }

            private string GetHistoryViewText()
            {
                if (!string.IsNullOrEmpty(_historyText))
                {
                    return _historyText;
                }
                return "No mod updates or installs recorded since launch.\r\n\r\n" +
                       "While this app runs in the tray, Steam updates and new Build 42 Workshop installs\r\n" +
                       "appear here automatically, newest batch first (alphabetical within each batch):\r\n" +
                       "  - Shows a notice and [ALERT: ...] line if an update shifts from [LUA] to\r\n" +
                       "    [JAVA] or [CHECK: ...], or if a new install has files worth reviewing.\r\n" +
                       "  - Includes clickable Workshop IDs, [Show Changelog], and [Open Local Folder] links.\r\n\r\n" +
                       "Other tabs:\r\n" +
                       "  - Recent on Disk (Offline):\tSee when installed mods last updated (even before launch).\r\n" +
                       "  - Pending (Steam):\tView Steam comparison results (click Check Steam Updates to refresh).";
            }

            private static bool HasModDiff(Dictionary<ulong, ModEntry> a, Dictionary<ulong, ModEntry> b)
            {
                if (a.Count != b.Count) return true;
                foreach (KeyValuePair<ulong, ModEntry> kvp in b)
                {
                    ModEntry old;
                    if (!a.TryGetValue(kvp.Key, out old)) return true;
                    if (kvp.Value.Manifest != old.Manifest || kvp.Value.TimeUpdated != old.TimeUpdated) return true;
                }
                return false;
            }

            private string BuildRecentDiskViewText()
            {
                Dictionary<ulong, ModEntry> current;
                if (!AcfParser.TryParseInstalled(_acfPath, MaxAcfBytes, out current))
                {
                    current = _mods;
                }
                else if (HasModDiff(_mods, current))
                {
                    // Let CheckForLocalUpdates own _mods updates so notifications/history are never swallowed
                    ScheduleDebounce();
                }

                if (current.Count == 0)
                {
                    return "No installed Project Zomboid Workshop mods found in appworkshop_108600.acf.";
                }

                if (_pendingCheckInFlight && _localScanInFlight && _metaCache.Count < current.Count)
                {
                    string progress = !string.IsNullOrEmpty(_pendingProgressText)
                        ? _pendingProgressText
                        : "Scanning local mod metadata...";
                    return progress + "\r\n\r\n(Your installed mod list will appear automatically once scanning finishes.)";
                }

                List<RecentDiskMod> list = new List<RecentDiskMod>(current.Count);
                foreach (KeyValuePair<ulong, ModEntry> kvp in current)
                {
                    RecentDiskMod rm = new RecentDiskMod();
                    rm.Id = kvp.Value.Id; rm.TimeUpdated = kvp.Value.TimeUpdated;
                    rm.Meta = ResolveMetaCached(rm.Id, false);
                    rm.DisplayName = FormatDisplayName(rm.Id, rm.Meta);
                    list.Add(rm);
                }
                list.Sort(delegate(RecentDiskMod a, RecentDiskMod b)
                {
                    int cmp = b.TimeUpdated.CompareTo(a.TimeUpdated);
                    if (cmp != 0) return cmp;
                    cmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                    return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
                });
                DateTime nowUtc = DateTime.UtcNow;
                string sourceLines = _steamTitleCache.Count > 0
                    ? ("Data source:\tappworkshop_108600.acf (local update times)\r\n" +
                       "Mod titles:\tFetched from Steam once per check (\"Check Steam Updates\" refreshes)")
                    : ("Data source:\tappworkshop_108600.acf (local update times; offline)\r\n" +
                       "Mod titles:\tNot loaded from Steam yet");
                StringBuilder sb = new StringBuilder(list.Count * 160 + 512);
                sb.Append("=== Recently Updated Mods on Disk (Newest First, ").Append(list.Count).Append(" installed) ===\r\n")
                  .Append(sourceLines).Append("\r\n")
                  .Append("Timestamps:\tWhen each author last updated on Steam (not local download time)\r\n\r\n")
                  .Append("Tag guide:\r\n")
                  .Append("  - [LUA]: Runs inside Project Zomboid's Lua sandbox.\r\n")
                  .Append("  - [JAVA] / [JAVA / ZombieBuddy] / [JAVA / FJL]: Runs compiled Java code outside the Lua sandbox (broader system access than Lua mods).\r\n")
                  .Append("  - [JAVA Framework]: Loader framework (e.g. ZombieBuddy) that enables Java mods to run.\r\n")
                  .Append("  - [CHECK: ...]: Automated file check, NOT a virus alert. Many flags are harmless (e.g. a .js/.bat\r\n")
                  .Append("    helper script or shared loader dependency) - click [Open Local Folder] to look.\r\n\r\n");
                for (int i = 0; i < list.Count; i++)
                {
                    RecentDiskMod rm = list[i];
                    sb.Append("  ").Append(i + 1).Append(". ").Append(rm.DisplayName).Append("\r\n")
                      .Append("     Updated: ").Append(FormatUnixLocal(rm.TimeUpdated))
                      .Append(" (").Append(FormatRelativeAge(rm.TimeUpdated, nowUtc))
                      .Append(")  |  ID: ").Append(rm.Id).Append(ModActionLinksSuffix).Append("\r\n");
                    AppendSubModLines(sb, rm.Meta, "       - ");
                    sb.Append("\r\n");
                }

                return sb.ToString();
            }

            private string GetPendingViewText()
            {
                if (_pendingCheckInFlight && !string.IsNullOrEmpty(_pendingProgressText))
                {
                    return _pendingProgressText;
                }

                if (!string.IsNullOrEmpty(_cachedPendingText))
                {
                    return _cachedPendingText;
                }

                return "Click \"Check Steam Updates\" to compare your local mods against Steam Workshop.\r\n\r\n" +
                       "Network policy:\r\n" +
                       "  - Runs once on launch + manual click (0 background polling)\r\n" +
                       "  - Sequential batches of 100 IDs per request\r\n" +
                       "  - 60-second cooldown between checks\r\n" +
                       "  - TLS mode: OS Default (negotiates TLS 1.3 / 1.2 automatically)";
            }

            private int GetRemainingCooldownSeconds()
            {
                DateTime now = DateTime.UtcNow;
                int rem = 0;
                if (_lastPendingCheckUtc != DateTime.MinValue)
                {
                    double elapsed = (now - _lastPendingCheckUtc).TotalSeconds;
                    if (elapsed < 0) rem = SteamCooldownSeconds;
                    else if (elapsed < SteamCooldownSeconds) rem = (int)Math.Ceiling(SteamCooldownSeconds - elapsed);
                }
                if (_steamBackoffUntilUtc > now)
                {
                    int backoffRem = (int)Math.Ceiling((_steamBackoffUntilUtc - now).TotalSeconds);
                    if (backoffRem > SteamRateLimitBackoffSeconds) backoffRem = SteamRateLimitBackoffSeconds;
                    if (backoffRem > rem) rem = backoffRem;
                }
                return rem < 0 ? 0 : rem;
            }

            private void StartPendingSteamCheck()
            {
                if (_pendingCheckInFlight) return;
                if (GetRemainingCooldownSeconds() > 0)
                {
                    RefreshViewerIfOpen();
                    return;
                }

                Dictionary<ulong, ModEntry> current;
                if (!AcfParser.TryParseInstalled(_acfPath, MaxAcfBytes, out current))
                {
                    current = _mods;
                }
                else if (HasModDiff(_mods, current))
                {
                    // Let CheckForLocalUpdates own _mods updates so notifications/history are never swallowed
                    ScheduleDebounce();
                }

                if (current.Count == 0)
                {
                    ClearPendingSnapshot();
                    _cachedPendingText = "No installed Project Zomboid Workshop mods found in appworkshop_108600.acf.";
                    RefreshViewerIfOpen();
                    return;
                }

                List<ModEntry> snapshot = new List<ModEntry>(current.Count);
                List<ulong> missingMetaIds = new List<ulong>();
                foreach (KeyValuePair<ulong, ModEntry> kvp in current)
                {
                    snapshot.Add(kvp.Value);
                    if (!_metaCache.ContainsKey(kvp.Value.Id))
                    {
                        missingMetaIds.Add(kvp.Value.Id);
                    }
                }

                _pendingCheckInFlight = true;
                _localScanInFlight = missingMetaIds.Count > 0;
                _lastPendingCheckUtc = DateTime.UtcNow;
                _pendingProgressText = missingMetaIds.Count > 0
                    ? ("Scanning local mod metadata...\r\nProgress: 0 / " + missingMetaIds.Count + " mods")
                    : ("Checking Steam Workshop sequentially (100 IDs per batch)...\r\n" +
                       "TLS mode:\t" + FormatTlsDisplay(_negotiatedTlsLabel) + "\r\n" +
                       "Progress:\t0 / " + snapshot.Count + " mods");
                RefreshViewerIfOpen();

                Thread worker = new Thread(delegate()
                {
                    RunSteamPendingWorker(snapshot, missingMetaIds);
                });
                worker.IsBackground = true;
                worker.Start();
            }

            private void RunSteamPendingWorker(List<ModEntry> snapshot, List<ulong> missingMetaIds)
            {
                bool postedFinalState = false;
                try
                {
                    Dictionary<ulong, WorkshopMeta> newlyResolved = new Dictionary<ulong, WorkshopMeta>();
                    int missTotal = missingMetaIds.Count;
                    Stopwatch scanSw = Stopwatch.StartNew();
                    long lastProgressMs = 0;
                    for (int i = 0; i < missTotal; i++)
                    {
                        if (_disposed) return;
                        ulong wid = missingMetaIds[i];
                        WorkshopMeta resolved = B42ModInfoResolver.ResolveWorkshopMeta(_contentDir, wid);
                        newlyResolved[wid] = resolved;

                        if (i + 1 == missTotal || (scanSw.ElapsedMilliseconds - lastProgressMs) >= 150)
                        {
                            lastProgressMs = scanSw.ElapsedMilliseconds;
                            int scanned = i + 1;
                            PostUiUpdate(delegate
                            {
                                _pendingProgressText = "Scanning local mod metadata...\r\nProgress: " + scanned + " / " + missTotal + " mods";
                                RefreshViewerIfOpen();
                            });
                        }
                    }

                    if (_disposed) return;

                    Dictionary<ulong, WorkshopMeta> readyMetas = newlyResolved;
                    PostUiUpdate(delegate
                    {
                        _localScanInFlight = false;
                        foreach (KeyValuePair<ulong, WorkshopMeta> kvp in readyMetas)
                        {
                            if (_mods.ContainsKey(kvp.Key) && !_metaCache.ContainsKey(kvp.Key))
                            {
                                _metaCache[kvp.Key] = kvp.Value;
                            }
                        }
                        if (_activeTab == ViewerTab.RecentDisk)
                        {
                            RefreshViewerIfOpen();
                        }
                    });

                    Dictionary<ulong, SteamWorkshopItem> remoteItems = new Dictionary<ulong, SteamWorkshopItem>();
                    string errorMessage = null;
                    string negotiatedTls = _negotiatedTlsLabel;
                    bool rateLimited = false;
                    int total = snapshot.Count;

                    for (int offset = 0; offset < total; offset += SteamBatchSize)
                    {
                        if (_disposed) return;
                        if (offset > 0)
                        {
                            int slices = Math.Max(1, SteamBatchDelayMs / 50);
                            for (int s = 0; s < slices && !_disposed; s++) Thread.Sleep(50);
                            if (_disposed) return;
                        }

                        int count = Math.Min(SteamBatchSize, total - offset);
                        List<ulong> batchIds = new List<ulong>(count);
                        for (int i = 0; i < count; i++)
                        {
                            batchIds.Add(snapshot[offset + i].Id);
                        }

                        string batchErr;
                        bool batchRateLimited;
                        string batchTls;
                        List<SteamWorkshopItem> batchResult = SteamWebApi.QueryPublishedFileDetails(batchIds, out batchErr, out batchRateLimited, out batchTls);
                        if (!string.IsNullOrEmpty(batchTls)) negotiatedTls = batchTls;
                        if (batchErr != null)
                        {
                            errorMessage = batchErr;
                            rateLimited = batchRateLimited;
                            break;
                        }

                        for (int i = 0; i < batchResult.Count; i++)
                        {
                            remoteItems[batchResult[i].Id] = batchResult[i];
                        }

                        int done = offset + count;
                        PostUiUpdate(delegate
                        {
                            _pendingProgressText = "Checking Steam Workshop sequentially (100 IDs per batch)...\r\n" +
                                                   "TLS mode:\t" + FormatTlsDisplay(negotiatedTls) + "\r\n" +
                                                   "Progress:\t" + done + " / " + total + " mods";
                            RefreshViewerIfOpen();
                        });
                    }

                    if (_disposed) return;

                    Dictionary<ulong, bool> checkedIds = new Dictionary<ulong, bool>(snapshot.Count);
                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        checkedIds[snapshot[i].Id] = true;
                    }

                    string errorReport = null;
                    if (errorMessage != null)
                    {
                        errorReport = "=== Steam Pending Update Check Failed ===\r\n" +
                                      "Checked at:\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" +
                                      "TLS mode:\t" + FormatTlsDisplay(negotiatedTls) + "\r\n\r\n" +
                                      "Error: " + errorMessage + "\r\n";
                    }

                    postedFinalState = true;
                    PostUiUpdate(delegate
                    {
                        foreach (KeyValuePair<ulong, SteamWorkshopItem> kvp in remoteItems)
                        {
                            if (_mods.ContainsKey(kvp.Key))
                            {
                                if (!string.IsNullOrEmpty(kvp.Value.Title)) _steamTitleCache[kvp.Key] = kvp.Value.Title;
                            }
                        }
                        if (rateLimited)
                        {
                            _steamBackoffUntilUtc = DateTime.UtcNow.AddSeconds(SteamRateLimitBackoffSeconds);
                        }
                        if (!string.IsNullOrEmpty(negotiatedTls)) _negotiatedTlsLabel = negotiatedTls;
                        _localScanInFlight = false;
                        _pendingCheckInFlight = false;
                        _pendingProgressText = null;

                        if (errorReport != null)
                        {
                            ClearPendingSnapshot();
                            _cachedPendingText = errorReport;
                        }
                        else
                        {
                            _lastRemoteItems = remoteItems;
                            _lastCheckedIds = checkedIds;
                            _lastInitialPendingIds = null;
                            _lastSnapshotLocal = DateTime.Now;
                            _lastSnapshotUtc = DateTime.UtcNow;
                            _lastLocalPendingSyncLocal = DateTime.MinValue;
                            _lastPendingTls = negotiatedTls;
                            PruneInactiveKeys(_lastRemoteItems, _mods);
                            PruneInactiveKeys(_lastCheckedIds, _mods);
                            RebuildPendingReportFromCache(true, false);
                        }
                        RefreshViewerIfOpen();
                    });
                }
                catch (Exception ex)
                {
                    string errText = SanitizeDisplayText(ex.Message, 256);
                    postedFinalState = true;
                    PostUiUpdate(delegate
                    {
                        _localScanInFlight = false;
                        _pendingCheckInFlight = false;
                        _pendingProgressText = null;
                        ClearPendingSnapshot();
                        _cachedPendingText = "=== Steam Pending Update Check Failed ===\r\n" +
                                             "Checked at:\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" +
                                             "TLS mode:\t" + FormatTlsDisplay(_negotiatedTlsLabel) + "\r\n\r\n" +
                                             "Unexpected error: " + errText + "\r\n";
                        RefreshViewerIfOpen();
                    });
                }
                finally
                {
                    if (!postedFinalState && !_disposed)
                    {
                        PostUiUpdate(delegate
                        {
                            _localScanInFlight = false;
                            _pendingCheckInFlight = false;
                            _pendingProgressText = null;
                            RefreshViewerIfOpen();
                        });
                    }
                }
            }

            private string FormatTlsDisplay(string negotiatedTls)
            {
                if (!string.IsNullOrEmpty(negotiatedTls))
                {
                    return _tlsDescription.StartsWith("OS Default", StringComparison.OrdinalIgnoreCase)
                        ? (negotiatedTls + " (OS Default / Schannel)")
                        : (negotiatedTls + " (" + _tlsDescription + ")");
                }
                return _tlsDescription;
            }

            private bool RebuildPendingReportFromCache(bool captureInitialPending, bool fromLocalUpdate)
            {
                if (_lastRemoteItems == null || _lastCheckedIds == null) return false;

                if (_mods.Count == 0)
                {
                    ClearPendingSnapshot();
                    const string emptyMsg = "No installed Project Zomboid Workshop mods found in appworkshop_108600.acf.";
                    if (!string.Equals(_cachedPendingText, emptyMsg, StringComparison.Ordinal))
                    {
                        _cachedPendingText = emptyMsg;
                        return true;
                    }
                    return false;
                }

                List<PendingSteamEntry> pending = new List<PendingSteamEntry>();
                List<PendingSteamEntry> unavailable = new List<PendingSteamEntry>();
                int upToDateCount = 0;
                int clearedLocallyCount = 0;
                int uncheckedCount = 0;

                foreach (KeyValuePair<ulong, ModEntry> kvp in _mods)
                {
                    ModEntry local = kvp.Value;
                    if (!_lastCheckedIds.ContainsKey(local.Id))
                    {
                        uncheckedCount++;
                        continue;
                    }

                    WorkshopMeta localMeta;
                    if (!_metaCache.TryGetValue(local.Id, out localMeta))
                    {
                        localMeta = ResolveMetaCached(local.Id, false);
                    }

                    SteamWorkshopItem remote;
                    if (!_lastRemoteItems.TryGetValue(local.Id, out remote))
                    {
                        PendingSteamEntry miss = new PendingSteamEntry();
                        miss.Id = local.Id;
                        miss.LocalTimeUpdated = local.TimeUpdated;
                        miss.Meta = localMeta;
                        unavailable.Add(miss);
                        continue;
                    }

                    string titleOverride = null;
                    if (!string.IsNullOrEmpty(remote.Title))
                    {
                        titleOverride = string.IsNullOrEmpty(localMeta.Tag)
                            ? remote.Title
                            : (remote.Title + localMeta.Tag);
                    }

                    if (remote.Result != 1)
                    {
                        PendingSteamEntry rem = new PendingSteamEntry();
                        rem.Id = local.Id;
                        rem.LocalTimeUpdated = local.TimeUpdated;
                        rem.Meta = localMeta;
                        rem.TitleOverride = titleOverride;
                        unavailable.Add(rem);
                    }
                    else if (remote.TimeUpdated > 0 && remote.TimeUpdated > local.TimeUpdated)
                    {
                        PendingSteamEntry upd = new PendingSteamEntry();
                        upd.Id = local.Id;
                        upd.LocalTimeUpdated = local.TimeUpdated;
                        upd.RemoteTimeUpdated = remote.TimeUpdated;
                        upd.Meta = localMeta;
                        upd.TitleOverride = titleOverride;
                        pending.Add(upd);
                    }
                    else
                    {
                        upToDateCount++;
                        if (!captureInitialPending && _lastInitialPendingIds != null && _lastInitialPendingIds.ContainsKey(local.Id))
                        {
                            clearedLocallyCount++;
                        }
                    }
                }

                if (captureInitialPending)
                {
                    Dictionary<ulong, bool> initPending = new Dictionary<ulong, bool>(pending.Count);
                    for (int i = 0; i < pending.Count; i++) initPending[pending[i].Id] = true;
                    _lastInitialPendingIds = initPending;
                }

                pending.Sort(delegate(PendingSteamEntry a, PendingSteamEntry b)
                {
                    int cmp = b.RemoteTimeUpdated.CompareTo(a.RemoteTimeUpdated);
                    if (cmp != 0) return cmp;
                    string na = a.TitleOverride ?? a.Meta.DisplayName;
                    string nb = b.TitleOverride ?? b.Meta.DisplayName;
                    return string.Compare(na, nb, StringComparison.OrdinalIgnoreCase);
                });

                unavailable.Sort(delegate(PendingSteamEntry a, PendingSteamEntry b)
                {
                    string na = a.TitleOverride ?? a.Meta.DisplayName;
                    string nb = b.TitleOverride ?? b.Meta.DisplayName;
                    return string.Compare(na, nb, StringComparison.OrdinalIgnoreCase);
                });

                DateTime ageRefUtc = (_lastSnapshotUtc != DateTime.MinValue) ? _lastSnapshotUtc : DateTime.UtcNow;
                StringBuilder bodySb = new StringBuilder();
                bodySb.Append("Summary:\t").Append(pending.Count).Append(" pending update(s), ")
                      .Append(upToDateCount).Append(" up to date");
                if (clearedLocallyCount > 0)
                {
                    bodySb.Append(" (").Append(clearedLocallyCount).Append(" updated locally since check)");
                }
                if (unavailable.Count > 0)
                {
                    bodySb.Append(", ").Append(unavailable.Count).Append(" removed/hidden on Steam");
                }
                if (uncheckedCount > 0)
                {
                    bodySb.Append(", ").Append(uncheckedCount).Append(" installed since check");
                }
                bodySb.Append("\r\n\r\n");

                if (pending.Count == 0)
                {
                    bodySb.Append("All available Workshop mods match Steam's latest timestamps.\r\n");
                }
                else
                {
                    bodySb.Append("--- Pending Updates on Steam (").Append(pending.Count).Append(") ---\r\n");
                    for (int i = 0; i < pending.Count; i++)
                    {
                        PendingSteamEntry p = pending[i];
                        string disp = p.TitleOverride ?? p.Meta.DisplayName;
                        bodySb.Append("  ").Append(i + 1).Append(". ").Append(disp)
                              .Append(" (ID: ").Append(p.Id).Append(")").Append(ModActionLinksSuffix).Append("\r\n")
                              .Append("     Local: ").Append(FormatUnixLocal(p.LocalTimeUpdated))
                              .Append("  ->  Steam: ").Append(FormatUnixLocal(p.RemoteTimeUpdated))
                              .Append(" (").Append(FormatRelativeAge(p.RemoteTimeUpdated, ageRefUtc)).Append(")\r\n");
                        AppendSubModLines(bodySb, p.Meta, "       - ");
                    }
                }

                if (unavailable.Count > 0)
                {
                    bodySb.Append("\r\n--- Removed / Hidden / Unavailable on Steam (").Append(unavailable.Count).Append(") ---\r\n");
                    for (int i = 0; i < unavailable.Count; i++)
                    {
                        PendingSteamEntry u = unavailable[i];
                        string disp = u.TitleOverride ?? u.Meta.DisplayName;
                        bodySb.Append("  ").Append(i + 1).Append(". ").Append(disp)
                              .Append(" (ID: ").Append(u.Id).Append(")").Append(OpenFolderLinkSuffix).Append("\r\n");
                        AppendSubModLines(bodySb, u.Meta, "       - ");
                    }
                }

                string body = bodySb.ToString();
                if (!captureInitialPending && string.Equals(body, _lastPendingBody, StringComparison.Ordinal))
                {
                    return false;
                }

                _lastPendingBody = body;
                if (fromLocalUpdate)
                {
                    _lastLocalPendingSyncLocal = DateTime.Now;
                }

                StringBuilder headerSb = new StringBuilder(body.Length + 192);
                headerSb.Append("=== Steam Workshop Pending Update Check ===\r\n")
                        .Append("Checked at:\t").Append(_lastSnapshotLocal.ToString("yyyy-MM-dd HH:mm:ss"));
                if (_lastLocalPendingSyncLocal != DateTime.MinValue)
                {
                    headerSb.Append(" (synced with local ACF at ").Append(_lastLocalPendingSyncLocal.ToString("HH:mm:ss")).Append(")");
                }
                headerSb.Append("\r\n")
                        .Append("TLS mode:\t").Append(FormatTlsDisplay(_lastPendingTls)).Append("\r\n")
                        .Append(body);

                _cachedPendingText = headerSb.ToString();
                return true;
            }

            private void PostUiUpdate(Action action)
            {
                if (_disposed || _uiInvoker.IsDisposed || !_uiInvoker.IsHandleCreated) return;
                try
                {
                    _uiInvoker.BeginInvoke((MethodInvoker)delegate
                    {
                        if (!_disposed) action();
                    });
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }

            private static string FormatUnixLocal(ulong unixSeconds)
            {
                if (unixSeconds == 0) return "unknown";
                try
                {
                    DateTime utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds((double)unixSeconds);
                    return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return "unknown";
                }
            }

            private static string FormatRelativeAge(ulong unixSeconds, DateTime nowUtc)
            {
                if (unixSeconds == 0) return "unknown";
                try
                {
                    DateTime utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds((double)unixSeconds);
                    TimeSpan diff = nowUtc - utc;
                    if (diff.TotalSeconds < 60) return "just now";
                    if (diff.TotalMinutes < 60) return ((int)diff.TotalMinutes) + "m ago";
                    if (diff.TotalHours < 24) return ((int)diff.TotalHours) + "h ago";
                    return ((int)diff.TotalDays) + "d ago";
                }
                catch (ArgumentOutOfRangeException)
                {
                    return "unknown";
                }
            }

            private string GetCurrentTabText()
            {
                if (_activeTab == ViewerTab.RecentDisk) return BuildRecentDiskViewText();
                if (_activeTab == ViewerTab.PendingSteam) return GetPendingViewText();
                return GetHistoryViewText();
            }

            private void RefreshViewerIfOpen()
            {
                if (_viewerForm != null && !_viewerForm.IsDisposed)
                {
                    _viewerForm.UpdateState(_activeTab, GetCurrentTabText(), _pendingCheckInFlight);
                }
            }

            private void OpenViewerAtTab(ViewerTab tab, bool triggerSteamCheck)
            {
                _activeTab = tab;
                if (tab == ViewerTab.PendingSteam && triggerSteamCheck)
                {
                    StartPendingSteamCheck();
                }

                if (_viewerForm == null || _viewerForm.IsDisposed)
                {
                    _viewerForm = new ViewerForm(
                        _appIcon ?? SystemIcons.Information,
                        _activeTab,
                        GetCurrentTabText(),
                        _pendingCheckInFlight,
                        OnTabSelectedFromUi,
                        OnCheckPendingFromUi,
                        GetRemainingCooldownSeconds,
                        OnClearHistory,
                        OnExitFromViewer,
                        OnOpenModFolderFromUi,
                        OnOpenWorkshopFolderFromUi
                    );
                    _viewerForm.FormClosed += delegate
                    {
                        _viewerForm = null;
                    };
                    _viewerForm.Show();
                }
                else
                {
                    if (_viewerForm.WindowState == FormWindowState.Minimized)
                    {
                        _viewerForm.WindowState = FormWindowState.Normal;
                    }
                    _viewerForm.UpdateState(_activeTab, GetCurrentTabText(), _pendingCheckInFlight);
                    _viewerForm.BringToFront();
                    _viewerForm.Activate();
                }
            }

            private void OnTabSelectedFromUi(ViewerTab tab)
            {
                _activeTab = tab;
                RefreshViewerIfOpen();
            }

            private void OnCheckPendingFromUi()
            {
                _activeTab = ViewerTab.PendingSteam;
                if (_pendingCheckInFlight)
                {
                    RefreshViewerIfOpen();
                    return;
                }
                StartPendingSteamCheck();
            }

            private void OnOpenHistoryTab(object sender, EventArgs e)
            {
                OpenViewerAtTab(ViewerTab.History, false);
            }

            private void OnOpenRecentTab(object sender, EventArgs e)
            {
                OpenViewerAtTab(ViewerTab.RecentDisk, false);
            }

            private void OnOpenPendingTab(object sender, EventArgs e)
            {
                OpenViewerAtTab(ViewerTab.PendingSteam, true);
            }

            private void OnClearHistory()
            {
                _historyText = string.Empty;
                _totalLogged = 0;
                RefreshViewerIfOpen();
            }

            private void OnExitFromViewer()
            {
                PostUiUpdate(delegate { ExitThread(); });
            }

            private void OnTestToast(object sender, EventArgs e)
            {
                ShowToast(AppName, "Notifications are working. Click here to open history.", ToolTipIcon.Info);
            }

            private static bool OpenDirectoryInExplorer(string dir)
            {
                try
                {
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "explorer.exe"
                    );
                    psi.Arguments = "\"" + dir + "\"";
                    psi.UseShellExecute = false;
                    using (Process proc = Process.Start(psi)) { }
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private bool OnOpenWorkshopFolderFromUi()
            {
                return OpenDirectoryInExplorer(_workshopDir);
            }

            private bool OnOpenModFolderFromUi(ulong wid)
            {
                if (wid == 0) return false;
                string modDir = Path.Combine(_contentDir, wid.ToString(CultureInfo.InvariantCulture));
                return OpenDirectoryInExplorer(modDir);
            }

            private void OnOpenWorkshopFolder(object sender, EventArgs e)
            {
                OpenDirectoryInExplorer(_workshopDir);
            }

            private void OnExitClick(object sender, EventArgs e)
            {
                ExitThread();
            }

            private void UpdateTrayTooltip()
            {
                string tip = TruncateSafe(AppName + " (" + _mods.Count + " mods)", 63);
                _trayIcon.Text = tip;
            }

            private void ShowToast(string title, string body, ToolTipIcon icon)
            {
                title = TruncateSafe(title, 63);
                body = TruncateSafe(body, 255);
                _trayIcon.ShowBalloonTip(5000, title, body, icon);
            }

            private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
            {
                _statusItem.Text = _watcher == null
                    ? (AppName + " (" + _mods.Count + " mods, watcher off)")
                    : (AppName + " (" + _mods.Count + " mods)");
                _viewHistoryItem.Text = _totalLogged > 0
                    ? "View Update History (" + _totalLogged + ")"
                    : "View Update History";

                if (_pendingCheckInFlight)
                {
                    _checkPendingItem.Text = "Checking Pending Updates...";
                    _checkPendingItem.Enabled = false;
                }
                else
                {
                    int rem = GetRemainingCooldownSeconds();
                    _checkPendingItem.Text = rem > 0
                        ? "Check Pending Updates (Steam, " + rem + "s)"
                        : "Check Pending Updates (Steam)";
                    _checkPendingItem.Enabled = true;
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (!_disposed && disposing)
                {
                    lock (_debounceLock)
                    {
                        _disposed = true;
                        _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    }

                    // Remove the tray icon first so nothing later in teardown can leave a ghost icon
                    _trayIcon.Visible = false;
                    _trayIcon.Icon = null;
                    _trayIcon.Dispose();

                    if (_stopWaitEvent != null)
                    {
                        try { _stopWaitEvent.Set(); } catch (Exception) { }
                        bool exited = true;
                        if (_wakeThread != null && !object.ReferenceEquals(Thread.CurrentThread, _wakeThread))
                        {
                            try { exited = _wakeThread.Join(250); } catch (Exception) { exited = false; }
                        }
                        if (exited)
                        {
                            _stopWaitEvent.Dispose();
                        }
                    }

                    if (_watcher != null)
                    {
                        try { _watcher.EnableRaisingEvents = false; } catch (Exception) { }
                        try { _watcher.Dispose(); } catch (Exception) { }
                        _watcher = null;
                    }
                    _debounceTimer.Dispose();

                    // Capture into a local variable because Close() raises FormClosed, which nulls _viewerForm
                    ViewerForm viewer = _viewerForm;
                    _viewerForm = null;
                    if (viewer != null && !viewer.IsDisposed)
                    {
                        viewer.Close();
                        if (!viewer.IsDisposed)
                        {
                            viewer.Dispose();
                        }
                    }

                    if (_trayAppIcon != null && !object.ReferenceEquals(_trayAppIcon, _appIcon))
                    {
                        _trayAppIcon.Dispose();
                    }
                    if (_appIcon != null)
                    {
                        _appIcon.Dispose();
                    }
                    _menu.Dispose();
                    _menuBoldFont.Dispose();
                    _baseFont.Dispose();
                    _uiInvoker.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class ViewerForm : Form
        {
            private const int WM_SETCURSOR = 0x0020, WM_NCACTIVATE = 0x0086, HTCLIENT = 1, EM_GETFIRSTVISIBLELINE = 0x00CE, EM_LINESCROLL = 0x00B6;
            private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19, DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
            private const uint SWP_NOSIZE = 0x0001u, SWP_NOMOVE = 0x0002u, SWP_NOZORDER = 0x0004u, SWP_NOACTIVATE = 0x0010u, SWP_FRAMECHANGED = 0x0020u;

            private static readonly Color DarkFormBg = Color.FromArgb(30, 30, 30);
            private static readonly Color DarkEditorBg = Color.FromArgb(37, 37, 38);
            private static readonly Color DarkTextFg = Color.FromArgb(220, 220, 220);
            private static readonly Color DarkLinkFg = Color.FromArgb(108, 182, 255);
            private static readonly Color DarkChangelogLinkFg = Color.FromArgb(110, 214, 216);
            private static readonly Color DarkFolderLinkFg = Color.FromArgb(222, 196, 142);
            private static readonly Color DarkLuaFg = Color.FromArgb(122, 208, 144);
            private static readonly Color DarkJavaFg = Color.FromArgb(242, 184, 75);
            private static readonly Color DarkFrameworkFg = Color.FromArgb(198, 155, 255);
            private static readonly Color DarkWarnFg = Color.FromArgb(255, 123, 114);
            private static readonly Color DarkHeaderFg = Color.FromArgb(168, 205, 245);
            private static readonly Color DarkBtnBg = Color.FromArgb(45, 45, 48);
            private static readonly Color DarkBtnHover = Color.FromArgb(62, 62, 66);
            private static readonly Color DarkBtnDown = Color.FromArgb(80, 80, 85);
            private static readonly Color DarkBorder = Color.FromArgb(74, 74, 79);
            private static readonly Color DarkMutedFg = Color.FromArgb(154, 154, 154);

            private static readonly Color LightTextFg = Color.FromArgb(24, 24, 24);
            private static readonly Color LightLinkFg = Color.FromArgb(0, 102, 204);
            private static readonly Color LightChangelogLinkFg = Color.FromArgb(0, 122, 130);
            private static readonly Color LightFolderLinkFg = Color.FromArgb(148, 98, 12);
            private static readonly Color LightLuaFg = Color.FromArgb(28, 125, 54);
            private static readonly Color LightJavaFg = Color.FromArgb(176, 102, 0);
            private static readonly Color LightFrameworkFg = Color.FromArgb(106, 58, 178);
            private static readonly Color LightWarnFg = Color.FromArgb(192, 38, 38);
            private static readonly Color LightHeaderFg = Color.FromArgb(25, 75, 130);
            private static readonly Color LightMutedFg = Color.FromArgb(100, 100, 100);
            private static readonly Color DarkCooldownBg = Color.FromArgb(74, 32, 32);
            private static readonly Color DarkCooldownFg = Color.FromArgb(236, 178, 178);
            private static readonly Color DarkCooldownBorder = Color.FromArgb(138, 62, 62);
            private static readonly Color DarkCheckingBg = Color.FromArgb(38, 38, 40);
            private static readonly Color DarkCheckingFg = Color.FromArgb(160, 160, 164);
            private static readonly Color DarkCheckingBorder = Color.FromArgb(62, 62, 66);
            private static readonly Color LightCooldownBg = Color.FromArgb(245, 224, 224);
            private static readonly Color LightCooldownFg = Color.FromArgb(136, 36, 36);
            private static readonly Color LightCooldownBorder = Color.FromArgb(192, 118, 118);
            private static readonly Color LightCheckingBg = Color.FromArgb(228, 228, 230);
            private static readonly Color LightCheckingFg = Color.FromArgb(96, 96, 100);
            private static readonly Color LightCheckingBorder = Color.FromArgb(178, 178, 182);
            private const string DefaultHintText = "ID and [Show Changelog] open in Steam (or browser if closed)  \u2022  Right-click for more";
            private static bool _sessionDarkMode = true;

            [DllImport("dwmapi.dll")]
            private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

            [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
            private static extern int SetWindowTheme(IntPtr hwnd, string appName, string idList);

            [DllImport("user32.dll")]
            private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

            [DllImport("user32.dll")]
            private static extern IntPtr SetCursor(IntPtr hCursor);
            [DllImport("user32.dll")]
            private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
            [DllImport("user32.dll")]
            private static extern IntPtr GetActiveWindow();

            private sealed class DarkColorTable : ProfessionalColorTable
            {
                public override Color MenuItemSelected { get { return DarkBtnHover; } }
                public override Color MenuItemSelectedGradientBegin { get { return DarkBtnHover; } }
                public override Color MenuItemSelectedGradientEnd { get { return DarkBtnHover; } }
                public override Color MenuItemPressedGradientBegin { get { return DarkBtnBg; } }
                public override Color MenuItemPressedGradientEnd { get { return DarkBtnBg; } }
                public override Color MenuItemBorder { get { return DarkBtnDown; } }
                public override Color MenuBorder { get { return DarkBorder; } }
                public override Color ToolStripDropDownBackground { get { return DarkEditorBg; } }
                public override Color ImageMarginGradientBegin { get { return DarkEditorBg; } }
                public override Color ImageMarginGradientMiddle { get { return DarkEditorBg; } }
                public override Color ImageMarginGradientEnd { get { return DarkEditorBg; } }
                public override Color SeparatorDark { get { return Color.FromArgb(70, 70, 74); } }
                public override Color SeparatorLight { get { return DarkEditorBg; } }
            }

            private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
            {
                public DarkMenuRenderer() : base(new DarkColorTable()) { }

                protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
                {
                    e.TextColor = e.Item.Enabled ? DarkTextFg : Color.FromArgb(128, 128, 128);
                    base.OnRenderItemText(e);
                }
            }

            private enum LinkKind { None = 0, WorkshopPage = 1, Changelog = 2, OpenLocalFolder = 3 }

            private sealed class LinkRichTextBox : RichTextBox
            {
                public string CachedLiveText = string.Empty;
                public bool UpdatedLineOnly;
                public Action<ulong> OnOpenLink;
                public Action<ulong> OnOpenChangelog;
                public Action<ulong> OnOpenFolder;
                private bool _overLink, _leftDown;
                private Point _downPoint;

                protected override void WndProc(ref Message m)
                {
                    if (m.Msg == WM_SETCURSOR && ((int)m.LParam.ToInt64() & 0xFFFF) == HTCLIENT && _overLink)
                    { SetCursor(Cursors.Hand.Handle); m.Result = (IntPtr)1; return; }
                    base.WndProc(ref m);
                }

                protected override void OnMouseMove(MouseEventArgs e)
                {
                    base.OnMouseMove(e);
                    ulong wid;
                    bool nowOver = (e.Button == MouseButtons.None) && GetLinkAtPoint(e.Location, out wid) != LinkKind.None && wid > 0;
                    if (nowOver != _overLink) { _overLink = nowOver; SetCursor(_overLink ? Cursors.Hand.Handle : Cursors.IBeam.Handle); }
                }

                protected override void OnMouseLeave(EventArgs e) { _overLink = false; _leftDown = false; base.OnMouseLeave(e); }
                protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _leftDown = true; _downPoint = e.Location; } base.OnMouseDown(e); }
                protected override void OnMouseUp(MouseEventArgs e)
                {
                    if (_leftDown && e.Button == MouseButtons.Left)
                    {
                        _leftDown = false;
                        if (SelectionLength == 0 && Math.Abs(e.X - _downPoint.X) <= 4 && Math.Abs(e.Y - _downPoint.Y) <= 4)
                        {
                            ulong wid; LinkKind k = GetLinkAtPoint(e.Location, out wid);
                            if (wid > 0)
                            {
                                if (k == LinkKind.WorkshopPage && OnOpenLink != null) OnOpenLink(wid);
                                else if (k == LinkKind.Changelog && OnOpenChangelog != null) OnOpenChangelog(wid);
                                else if (k == LinkKind.OpenLocalFolder && OnOpenFolder != null) OnOpenFolder(wid);
                            }
                        }
                    }
                    base.OnMouseUp(e);
                }

                private bool PointInSpan(string text, int s, int e, Point pt)
                {
                    if (e <= s) return false;
                    Point pStart = GetPositionFromCharIndex(s);
                    int rightX = (e < text.Length && text[e] != '\n' && text[e] != '\r')
                        ? GetPositionFromCharIndex(e).X
                        : (GetPositionFromCharIndex(e - 1).X + Math.Max(5, (GetPositionFromCharIndex(e - 1).X - pStart.X) / Math.Max(1, e - s - 1)) + 2);
                    int lineH = (int)Math.Ceiling(Font.Height * ZoomFactor) + 3;
                    return pt.X >= pStart.X - 1 && pt.X <= rightX && pt.Y >= pStart.Y && pt.Y <= pStart.Y + lineH;
                }

                private LinkKind GetLinkAtPoint(Point pt, out ulong wid)
                {
                    wid = 0; string text = CachedLiveText;
                    if (string.IsNullOrEmpty(text) || !IsHandleCreated) return LinkKind.None;
                    int idx = Math.Max(0, Math.Min(text.Length, GetCharIndexFromPosition(pt)));
                    int ls = (idx > 0) ? text.LastIndexOf('\n', idx - 1) : -1; ls = (ls < 0) ? 0 : (ls + 1);
                    int le = (idx < text.Length) ? text.IndexOf('\n', idx) : text.Length; if (le < 0) le = text.Length;
                    int ns, ne, cs, ce, fs, fe; ulong parsed;
                    if (!TryFindLinkSpansOnLine(text, ls, le, UpdatedLineOnly, out ns, out ne, out cs, out ce, out fs, out fe, out parsed)) return LinkKind.None;
                    if (PointInSpan(text, ns, ne, pt)) { wid = parsed; return LinkKind.WorkshopPage; }
                    if (ce > cs && PointInSpan(text, cs, ce, pt)) { wid = parsed; return LinkKind.Changelog; }
                    if (fe > fs && PointInSpan(text, fs, fe, pt)) { wid = parsed; return LinkKind.OpenLocalFolder; }
                    return LinkKind.None;
                }
            }

            private sealed class CooldownButton : Button
            {
                private const TextFormatFlags DrawFlags = TextFormatFlags.HorizontalCenter |
                                                          TextFormatFlags.VerticalCenter |
                                                          TextFormatFlags.SingleLine |
                                                          TextFormatFlags.NoPrefix |
                                                          TextFormatFlags.EndEllipsis;
                private bool _useCustomDisabled;
                private Color _disabledBg;
                private Color _disabledFg;
                private Color _disabledBorder;
                private SolidBrush _bgBrush;
                private Pen _borderPen;

                public CooldownButton()
                {
                    DoubleBuffered = true;
                }

                public void SetDisabledStyle(Color bg, Color fg, Color border)
                {
                    if (_useCustomDisabled && _disabledBg == bg && _disabledFg == fg && _disabledBorder == border) return;
                    DisposeDisabledResources();
                    _useCustomDisabled = true;
                    _disabledBg = bg;
                    _disabledFg = fg;
                    _disabledBorder = border;
                    _bgBrush = new SolidBrush(bg);
                    _borderPen = new Pen(border, 1f);
                    Invalidate();
                }

                public void ClearDisabledStyle()
                {
                    if (!_useCustomDisabled) return;
                    _useCustomDisabled = false;
                    DisposeDisabledResources();
                    Invalidate();
                }

                private void DisposeDisabledResources()
                {
                    if (_bgBrush != null) { _bgBrush.Dispose(); _bgBrush = null; }
                    if (_borderPen != null) { _borderPen.Dispose(); _borderPen = null; }
                }

                protected override void OnPaint(PaintEventArgs pevent)
                {
                    if (!Enabled && _useCustomDisabled && _bgBrush != null && _borderPen != null)
                    {
                        Graphics g = pevent.Graphics;
                        Rectangle r = ClientRectangle;
                        g.FillRectangle(_bgBrush, r);
                        if (r.Width > 1 && r.Height > 1)
                        {
                            g.DrawRectangle(_borderPen, 0, 0, r.Width - 1, r.Height - 1);
                        }
                        TextRenderer.DrawText(g, Text, Font, r, _disabledFg, DrawFlags);
                        return;
                    }
                    base.OnPaint(pevent);
                }

                protected override void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        DisposeDisabledResources();
                    }
                    base.Dispose(disposing);
                }
            }

            private readonly float _dpiScale;
            private readonly Button _historyBtn;
            private readonly Button _recentBtn;
            private readonly Button _pendingBtn;
            private readonly CooldownButton _recheckBtn;
            private readonly Label _filterLabel;
            private readonly Panel _filterFrame;
            private readonly TextBox _filterBox;
            private readonly Button _filterClearBtn;
            private readonly CheckBox _riskOnlyChk;
            private readonly Label _filterCountLabel;
            private readonly System.Windows.Forms.Timer _filterTimer;
            private readonly Label _hintLabel;
            private readonly Label _feedbackLabel;
            private readonly Panel _editorFrame;
            private readonly LinkRichTextBox _logBox;
            private readonly ContextMenuStrip _logMenu;
            private readonly ToolStripMenuItem _openBrowserItem;
            private readonly ToolStripMenuItem _openSteamItem;
            private readonly ToolStripMenuItem _viewChangelogItem;
            private readonly ToolStripMenuItem _openFolderItem;
            private readonly ToolStripMenuItem _copyIdItem;
            private readonly ToolStripMenuItem _copySelItem;
            private readonly Button _copyBtn;
            private readonly Button _workshopBtn;
            private readonly Button _themeBtn;
            private readonly Button _browserBtn;
            private readonly ContextMenuStrip _browserMenu;
            private Image _browserBtnIcon;
            private readonly ToolTip _toolTip = new ToolTip();
            private readonly Button _clearBtn;
            private readonly Button _hideBtn;
            private readonly Button _exitBtn;
            private readonly Font _normalFont;
            private readonly Font _boldFont;
            private readonly DarkMenuRenderer _darkMenuRenderer = new DarkMenuRenderer();
            private readonly Action<ViewerTab> _onSelectTab;
            private readonly Action _onCheckPending;
            private readonly Func<int> _getCooldownSeconds;
            private readonly System.Windows.Forms.Timer _cooldownTimer;
            private bool _pendingInFlight;
            private int _lastShownCooldownSec = -1;
            private readonly Action _onClear;
            private readonly Action _onExitApp;
            private readonly Func<ulong, bool> _onOpenModFolder;
            private readonly Func<bool> _onOpenWorkshopFolder;
            private readonly System.Windows.Forms.Timer _statusTimer;
            private string _lastRawText = string.Empty;
            private string _displayText = string.Empty;
            private ViewerTab _lastActiveTab;
            private ulong _contextMenuWid;
            private ulong _pendingFallbackWid;
            private bool _pendingFallbackIsChangelog;
            private DateTime _pendingFallbackUntilUtc = DateTime.MinValue;
            private DateTime _browserMenuClosedUtc = DateTime.MinValue;
            private bool _darkMode;
            private int _statusLevel;

            public ViewerForm(Icon appIcon, ViewerTab initialTab, string initialText, bool pendingInFlight,
                              Action<ViewerTab> onSelectTab, Action onCheckPending, Func<int> getCooldownSeconds,
                              Action onClear, Action onExitApp,
                              Func<ulong, bool> onOpenModFolder,
                              Func<bool> onOpenWorkshopFolder)
            {
                _onSelectTab = onSelectTab; _onCheckPending = onCheckPending; _getCooldownSeconds = getCooldownSeconds;
                _onClear = onClear; _onExitApp = onExitApp;
                _onOpenModFolder = onOpenModFolder;
                _onOpenWorkshopFolder = onOpenWorkshopFolder;
                _lastActiveTab = initialTab;
                _pendingInFlight = pendingInFlight;
                _darkMode = _sessionDarkMode;
                _normalFont = SystemFonts.MessageBoxFont;
                _boldFont = new Font(_normalFont, FontStyle.Bold);

                using (Graphics g = CreateGraphics())
                {
                    _dpiScale = g.DpiY > 96.0f ? (g.DpiY / 96.0f) : 1.0f;
                }

                Text = AppName + " v" + AppVersion + " - Mod Explorer";
                Icon = appIcon ?? SystemIcons.Information;
                Font = _normalFont;
                StartPosition = FormStartPosition.CenterScreen;

                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                int targetW = Math.Min(ScalePx(780), Math.Max(480, (int)(wa.Width * 0.85)));
                int targetH = Math.Min(ScalePx(560), Math.Max(320, (int)(wa.Height * 0.85)));
                ClientSize = new Size(targetW, targetH);
                MinimumSize = new Size(ScalePx(744), ScalePx(320));

                _historyBtn = new Button();
                _historyBtn.Text = "Update History";
                _historyBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _historyBtn.Click += delegate { if (_onSelectTab != null) _onSelectTab(ViewerTab.History); };

                _recentBtn = new Button();
                _recentBtn.Text = "Recent on Disk (Offline)";
                _recentBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _recentBtn.Click += delegate { if (_onSelectTab != null) _onSelectTab(ViewerTab.RecentDisk); };

                _pendingBtn = new Button();
                _pendingBtn.Text = "Pending (Steam)";
                _pendingBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _pendingBtn.Click += delegate { if (_onSelectTab != null) _onSelectTab(ViewerTab.PendingSteam); };

                _recheckBtn = new CooldownButton();
                _recheckBtn.Text = "Check Steam Updates";
                _recheckBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                _recheckBtn.Click += delegate { if (_onCheckPending != null) _onCheckPending(); };

                _cooldownTimer = new System.Windows.Forms.Timer();
                _cooldownTimer.Interval = 1000;
                _cooldownTimer.Tick += delegate { SyncRecheckButtonState(); };

                _openBrowserItem = new ToolStripMenuItem("Open in Default Browser", null, delegate { OpenWorkshopInBrowser(_contextMenuWid, false); });
                _filterLabel = new Label(); _filterLabel.Text = "Filter:"; _filterLabel.TextAlign = ContentAlignment.MiddleLeft; _filterLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _filterFrame = new Panel(); _filterFrame.Padding = new Padding(1); _filterFrame.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _filterBox = new TextBox(); _filterBox.BorderStyle = BorderStyle.None; _filterBox.Font = _normalFont; _filterBox.Dock = DockStyle.Fill;
                _filterBox.TextChanged += delegate { _filterTimer.Stop(); _filterTimer.Start(); };
                _filterFrame.Controls.Add(_filterBox);
                _filterClearBtn = new Button(); _filterClearBtn.Text = "X"; _filterClearBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _filterClearBtn.Click += delegate { _filterBox.Text = string.Empty; _filterTimer.Stop(); RefreshDisplayedText(0); _filterBox.Focus(); };
                _riskOnlyChk = new CheckBox(); _riskOnlyChk.Text = "Java / CHECK only"; _riskOnlyChk.AutoSize = false; _riskOnlyChk.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                _riskOnlyChk.CheckedChanged += delegate { _filterTimer.Stop(); RefreshDisplayedText(0); };
                _filterCountLabel = new Label(); _filterCountLabel.TextAlign = ContentAlignment.MiddleRight; _filterCountLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                _filterTimer = new System.Windows.Forms.Timer(); _filterTimer.Interval = 150;
                _filterTimer.Tick += delegate { _filterTimer.Stop(); RefreshDisplayedText(0); };
                _openSteamItem = new ToolStripMenuItem("Open in Steam", null, delegate { OpenWorkshopInSteamOrConfirm(_contextMenuWid, false); });
                _viewChangelogItem = new ToolStripMenuItem("Open Changelog in Steam", null, delegate { OpenWorkshopInSteamOrConfirm(_contextMenuWid, true); });
                _openFolderItem = new ToolStripMenuItem("Open Local Folder", null, delegate { OpenModLocalFolder(_contextMenuWid); });
                _copyIdItem = new ToolStripMenuItem("Copy Workshop ID", null, OnCopyIdClick);
                _copySelItem = new ToolStripMenuItem("Copy Selected", null, OnCopySelectedClick);
                ToolStripMenuItem copyAllItem = new ToolStripMenuItem("Copy to Clipboard", null, OnCopyClick);

                _logMenu = new ContextMenuStrip();
                _logMenu.ShowImageMargin = false;
                _logMenu.Font = _normalFont;
                _logMenu.Opening += OnLogMenuOpening;
                ToolStripMenuItem openClBrowserItem = new ToolStripMenuItem("Open Changelog in Browser", null, delegate { OpenWorkshopInBrowser(_contextMenuWid, true); });
                openClBrowserItem.Name = "clBrowser";
                _logMenu.Items.Add(_openSteamItem);
                _logMenu.Items.Add(_openBrowserItem);
                _logMenu.Items.Add(_viewChangelogItem);
                _logMenu.Items.Add(openClBrowserItem);
                _logMenu.Items.Add(_openFolderItem);
                _logMenu.Items.Add(_copyIdItem);
                _logMenu.Items.Add(new ToolStripSeparator());
                _logMenu.Items.Add(_copySelItem);
                _logMenu.Items.Add(copyAllItem);

                _hintLabel = new Label();
                _hintLabel.Text = DefaultHintText;
                _hintLabel.AutoEllipsis = true;
                _hintLabel.TextAlign = ContentAlignment.MiddleLeft;
                _hintLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                _feedbackLabel = new Label();
                _feedbackLabel.AutoEllipsis = true;
                _feedbackLabel.TextAlign = ContentAlignment.MiddleRight;
                _feedbackLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                _feedbackLabel.Visible = false;

                _statusTimer = new System.Windows.Forms.Timer();
                _statusTimer.Interval = 2500;
                _statusTimer.Tick += delegate
                {
                    _statusTimer.Stop();
                    _feedbackLabel.Visible = false;
                    _feedbackLabel.Text = string.Empty;
                    LayoutHintRow();
                };

                _editorFrame = new Panel();
                _editorFrame.Padding = new Padding(1);
                _editorFrame.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

                _logBox = new LinkRichTextBox();
                _logBox.Multiline = true;
                _logBox.ReadOnly = true;
                _logBox.DetectUrls = false;
                _logBox.WordWrap = false;
                _logBox.ScrollBars = RichTextBoxScrollBars.Both;
                _logBox.BorderStyle = BorderStyle.None;
                _logBox.ShortcutsEnabled = true;
                _logBox.MaxLength = 0;
                _logBox.Font = _normalFont;
                _logBox.ContextMenuStrip = _logMenu;
                _logBox.Dock = DockStyle.Fill;
                _logBox.HandleCreated += delegate { ApplyNativeChromeTheme(); };
                _logBox.OnOpenLink = delegate(ulong wid) { OpenWorkshopInSteamOrConfirm(wid, false); };
                _logBox.OnOpenChangelog = delegate(ulong wid) { OpenWorkshopInSteamOrConfirm(wid, true); };
                _logBox.OnOpenFolder = OpenModLocalFolder;

                _editorFrame.Controls.Add(_logBox);

                _copyBtn = new Button();
                _copyBtn.Text = "Copy to Clipboard";
                _copyBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                _copyBtn.Click += OnCopyClick;

                _workshopBtn = new Button();
                _workshopBtn.Text = "Workshop Folder";
                _workshopBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                _workshopBtn.Click += OnOpenWorkshopFolderClick;

                _themeBtn = new Button();
                _themeBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                _themeBtn.Click += OnToggleThemeClick;

                _browserMenu = new ContextMenuStrip();
                _browserMenu.ShowImageMargin = false;
                _browserMenu.Font = _normalFont;
                _browserMenu.Closed += delegate(object s, ToolStripDropDownClosedEventArgs ce)
                {
                    if (ce.CloseReason == ToolStripDropDownCloseReason.AppClicked)
                        _browserMenuClosedUtc = DateTime.UtcNow;
                };

                _browserBtn = new Button();
                _browserBtn.Text = "Pick Browser \u25BE";
                _browserBtn.ImageAlign = ContentAlignment.MiddleLeft;
                _browserBtn.TextAlign = ContentAlignment.MiddleCenter;
                _browserBtn.TextImageRelation = TextImageRelation.ImageBeforeText;
                _browserBtn.UseMnemonic = false;
                _browserBtn.AutoEllipsis = true;
                _browserBtn.Padding = new Padding(ScalePx(3), 0, ScalePx(2), 0);
                _browserBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                _browserBtn.Click += delegate
                {
                    _toolTip.Hide(_browserBtn);
                    if ((DateTime.UtcNow - _browserMenuClosedUtc).TotalMilliseconds < 250) return;
                    PopulateBrowserMenu();
                    if (_browserMenu.Items.Count > 0)
                        _browserMenu.Show(_browserBtn, new Point(0, _browserBtn.Height));
                };

                _clearBtn = new Button();
                _clearBtn.Text = "Clear History";
                _clearBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
                _clearBtn.Click += OnClearClick;

                _hideBtn = new Button();
                _hideBtn.Text = "Hide to Tray";
                _hideBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
                _hideBtn.Click += delegate { Close(); };

                _exitBtn = new Button();
                _exitBtn.Text = "Exit";
                _exitBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
                _exitBtn.Click += delegate { if (_onExitApp != null) _onExitApp(); };

                Controls.Add(_historyBtn);
                Controls.Add(_recentBtn);
                Controls.Add(_pendingBtn);
                Controls.Add(_recheckBtn);
                Controls.AddRange(new Control[] { _filterLabel, _filterFrame, _filterClearBtn, _riskOnlyChk, _filterCountLabel });
                Controls.Add(_hintLabel);
                Controls.Add(_feedbackLabel);
                Controls.Add(_editorFrame);
                Controls.Add(_copyBtn);
                Controls.Add(_workshopBtn);
                Controls.Add(_themeBtn);
                Controls.Add(_browserBtn);
                Controls.Add(_clearBtn);
                Controls.Add(_hideBtn);
                Controls.Add(_exitBtn);

                CancelButton = _hideBtn;

                LayoutControls();
                ApplyTheme();
                SyncBrowserButton();
                UpdateState(initialTab, initialText, pendingInFlight);

                HandleCreated += delegate { ApplyNativeChromeTheme(); };
                Resize += delegate { LayoutControls(); SyncRecheckButtonState(); };
                Shown += delegate
                {
                    ApplyNativeChromeTheme();
                    _logBox.Select(0, 0);
                    _logBox.ScrollToCaret();
                    _logBox.Focus();
                };
            }

            private int ScalePx(int px)
            {
                return (int)Math.Round(px * _dpiScale);
            }

            private int GetFirstVisibleLine() { return _logBox.IsHandleCreated ? SendMessage(_logBox.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero).ToInt32() : 0; }
            private void ScrollToTopLine(int targetTopLine) { if (_logBox.IsHandleCreated && targetTopLine > 0) { int d = targetTopLine - GetFirstVisibleLine(); if (d != 0) SendMessage(_logBox.Handle, EM_LINESCROLL, IntPtr.Zero, new IntPtr(d)); } }
            private void OnToggleThemeClick(object sender, EventArgs e)
            {
                _darkMode = !_darkMode; _sessionDarkMode = _darkMode;
                int topLine = GetFirstVisibleLine();
                ApplyTheme();
                RenderTextAsRtf(_displayText, topLine);
                _logBox.Focus();
            }

            private void ShowFeedback(string message, bool isError)
            {
                ShowFeedbackLevel(message, isError ? 2 : 0, 2500);
            }

            private void ShowFeedbackLevel(string message, int level, int durationMs)
            {
                _statusTimer.Stop();
                _statusTimer.Interval = durationMs;
                _feedbackLabel.Text = message ?? string.Empty;
                _statusLevel = level;
                ApplyHintColor(true);
                _feedbackLabel.Visible = (_feedbackLabel.Text.Length > 0);
                LayoutHintRow();
                _statusTimer.Start();
            }

            private void ApplyHintColor(bool isTemporary)
            {
                Color bg = _darkMode ? DarkFormBg : SystemColors.Control;
                _hintLabel.ForeColor = _darkMode ? DarkMutedFg : SystemColors.GrayText;
                _hintLabel.BackColor = bg;
                _feedbackLabel.BackColor = bg;
                if (isTemporary)
                {
                    if (_statusLevel == 2)
                        _feedbackLabel.ForeColor = _darkMode ? Color.FromArgb(240, 130, 130) : Color.FromArgb(180, 30, 30);
                    else if (_statusLevel == 1)
                        _feedbackLabel.ForeColor = _darkMode ? DarkJavaFg : LightJavaFg;
                    else
                        _feedbackLabel.ForeColor = _darkMode ? Color.FromArgb(120, 210, 140) : Color.FromArgb(20, 120, 40);
                }
            }

            private void LayoutHintRow()
            {
                int pad = ScalePx(10);
                int fTop = pad + ScalePx(28) + ScalePx(6);
                int hintTop = fTop + ScalePx(22) + ScalePx(4);
                int hintH = ScalePx(18);
                int totalW = Math.Max(40, ClientSize.Width - pad * 2 - ScalePx(4));
                int left = pad + ScalePx(2);

                if (_feedbackLabel.Visible && !string.IsNullOrEmpty(_feedbackLabel.Text))
                {
                    int measured = TextRenderer.MeasureText(_feedbackLabel.Text, Font).Width + ScalePx(6);
                    int maxFb = Math.Max(ScalePx(100), (totalW * 68) / 100);
                    int fbW = Math.Min(measured, maxFb);
                    int gap = ScalePx(8);
                    int hintW = Math.Max(40, totalW - fbW - gap);
                    _hintLabel.SetBounds(left, hintTop, hintW, hintH);
                    _feedbackLabel.SetBounds(left + totalW - fbW, hintTop, fbW, hintH);
                }
                else
                {
                    _hintLabel.SetBounds(left, hintTop, totalW, hintH);
                }
            }

            private void StyleButton(Button btn)
            {
                if (_darkMode)
                {
                    btn.FlatStyle = FlatStyle.Flat;
                    btn.UseVisualStyleBackColor = false;
                    btn.BackColor = DarkBtnBg;
                    btn.ForeColor = DarkTextFg;
                    btn.FlatAppearance.BorderColor = DarkBorder;
                    btn.FlatAppearance.BorderSize = 1;
                    btn.FlatAppearance.MouseOverBackColor = DarkBtnHover;
                    btn.FlatAppearance.MouseDownBackColor = DarkBtnDown;
                }
                else
                {
                    btn.FlatStyle = FlatStyle.Standard;
                    btn.UseVisualStyleBackColor = true;
                    btn.BackColor = SystemColors.Control;
                    btn.ForeColor = SystemColors.ControlText;
                }
            }

            private void ApplyTheme()
            {
                if (_darkMode)
                {
                    BackColor = DarkFormBg;
                    ForeColor = DarkTextFg;
                    ApplyHintColor(_statusTimer.Enabled);
                    _editorFrame.BackColor = DarkBorder;
                    _logBox.BackColor = DarkEditorBg;
                    _logBox.ForeColor = DarkTextFg;
                    _themeBtn.Text = "Light Mode";
                    _logMenu.Renderer = _darkMenuRenderer;
                    _browserMenu.Renderer = _darkMenuRenderer;
                }
                else
                {
                    BackColor = SystemColors.Control;
                    ForeColor = SystemColors.ControlText;
                    ApplyHintColor(_statusTimer.Enabled);
                    _editorFrame.BackColor = SystemColors.ActiveBorder;
                    _logBox.BackColor = SystemColors.Window;
                    _logBox.ForeColor = SystemColors.WindowText;
                    _themeBtn.Text = "Dark Mode";
                    _logMenu.RenderMode = ToolStripRenderMode.Professional;
                    _browserMenu.RenderMode = ToolStripRenderMode.Professional;
                }

                _filterLabel.ForeColor = _darkMode ? DarkTextFg : SystemColors.ControlText;
                _filterLabel.BackColor = BackColor;
                _filterFrame.BackColor = _darkMode ? DarkBorder : SystemColors.ActiveBorder;
                _filterBox.BackColor = _darkMode ? DarkEditorBg : SystemColors.Window;
                _filterBox.ForeColor = _darkMode ? DarkTextFg : SystemColors.WindowText;
                _riskOnlyChk.ForeColor = _darkMode ? DarkJavaFg : LightJavaFg;
                _riskOnlyChk.BackColor = BackColor;
                _filterCountLabel.ForeColor = _darkMode ? DarkMutedFg : LightMutedFg;
                _filterCountLabel.BackColor = BackColor;
                StyleButton(_filterClearBtn);
                StyleButton(_historyBtn);
                StyleButton(_recentBtn);
                StyleButton(_pendingBtn);
                StyleButton(_recheckBtn);
                SyncRecheckButtonState();
                StyleButton(_copyBtn);
                StyleButton(_workshopBtn);
                StyleButton(_themeBtn);
                StyleButton(_browserBtn);
                StyleButton(_clearBtn);
                StyleButton(_hideBtn);
                StyleButton(_exitBtn);

                ApplyNativeChromeTheme();
            }

            private void ApplyNativeChromeTheme()
            {
                if (IsHandleCreated)
                {
                    try
                    {
                        int useDark = _darkMode ? 1 : 0;
                        int hr = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, 4);
                        if (hr != 0)
                        {
                            DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref useDark, 4);
                        }
                        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                            SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                        if (Visible)
                        {
                            bool isAct = (GetActiveWindow() == Handle);
                            SendMessage(Handle, WM_NCACTIVATE, new IntPtr(isAct ? 0 : 1), IntPtr.Zero);
                            SendMessage(Handle, WM_NCACTIVATE, new IntPtr(isAct ? 1 : 0), IntPtr.Zero);
                        }
                    }
                    catch (Exception) { }
                }

                if (_logBox != null && _logBox.IsHandleCreated)
                {
                    try
                    {
                        SetWindowTheme(_logBox.Handle, _darkMode ? "DarkMode_Explorer" : "Explorer", null);
                        SetWindowPos(_logBox.Handle, IntPtr.Zero, 0, 0, 0, 0,
                            SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                    }
                    catch (Exception) { }
                }
            }

            private void SyncRecheckButtonState()
            {
                if (WindowState == FormWindowState.Minimized)
                {
                    if (_cooldownTimer.Enabled) _cooldownTimer.Stop();
                    return;
                }

                if (_pendingInFlight)
                {
                    if (_cooldownTimer.Enabled) _cooldownTimer.Stop();
                    _lastShownCooldownSec = -1;
                    _recheckBtn.SetDisabledStyle(
                        _darkMode ? DarkCheckingBg : LightCheckingBg,
                        _darkMode ? DarkCheckingFg : LightCheckingFg,
                        _darkMode ? DarkCheckingBorder : LightCheckingBorder
                    );
                    if (_recheckBtn.Text != "Checking Steam...") _recheckBtn.Text = "Checking Steam...";
                    if (_recheckBtn.Enabled) _recheckBtn.Enabled = false;
                    return;
                }

                int rem = _getCooldownSeconds != null ? _getCooldownSeconds() : 0;
                if (rem > 0)
                {
                    if (!_cooldownTimer.Enabled) _cooldownTimer.Start();
                    _recheckBtn.SetDisabledStyle(
                        _darkMode ? DarkCooldownBg : LightCooldownBg,
                        _darkMode ? DarkCooldownFg : LightCooldownFg,
                        _darkMode ? DarkCooldownBorder : LightCooldownBorder
                    );
                    if (rem != _lastShownCooldownSec)
                    {
                        _lastShownCooldownSec = rem;
                        _recheckBtn.Text = "Steam Cooldown (" + rem + "s)";
                    }
                    if (_recheckBtn.Enabled) _recheckBtn.Enabled = false;
                    return;
                }

                if (_cooldownTimer.Enabled) _cooldownTimer.Stop();
                _lastShownCooldownSec = 0;
                _recheckBtn.ClearDisabledStyle();
                if (_recheckBtn.Text != "Check Steam Updates") _recheckBtn.Text = "Check Steam Updates";
                if (!_recheckBtn.Enabled) _recheckBtn.Enabled = true;
            }

            public void UpdateState(ViewerTab activeTab, string text, bool pendingInFlight)
            {
                _pendingInFlight = pendingInFlight;
                _historyBtn.Font = (activeTab == ViewerTab.History) ? _boldFont : _normalFont;
                _recentBtn.Font = (activeTab == ViewerTab.RecentDisk) ? _boldFont : _normalFont;
                _pendingBtn.Font = (activeTab == ViewerTab.PendingSteam) ? _boldFont : _normalFont;

                SyncRecheckButtonState();
                _clearBtn.Enabled = (activeTab == ViewerTab.History);

                bool sameTab = (activeTab == _lastActiveTab);
                _lastActiveTab = activeTab;

                string safeText = text ?? string.Empty;
                if (!string.Equals(_lastRawText, safeText, StringComparison.Ordinal))
                {
                    int restoreTopLine = (sameTab && _logBox.IsHandleCreated) ? GetFirstVisibleLine() : 0;
                    _lastRawText = safeText;
                    RefreshDisplayedText(restoreTopLine);
                }
            }

            private void RefreshDisplayedText(int restoreTopLine)
            {
                int shown, total;
                string filtered = ApplyTextFilter(_lastRawText, _filterBox.Text, _riskOnlyChk.Checked, out shown, out total);
                bool active = !string.IsNullOrEmpty((_filterBox.Text ?? string.Empty).Trim()) || _riskOnlyChk.Checked;
                _filterCountLabel.Text = total > 0 ? (active ? ("Showing " + shown + " / " + total) : (total + " entries")) : string.Empty;
                _filterClearBtn.Enabled = (_filterBox.Text.Length > 0);
                _displayText = filtered;
                RenderTextAsRtf(filtered, restoreTopLine);
            }

            private static bool IsModStartLine(string line)
            {
                if (line.Length < 5 || line[0] != ' ' || line[1] != ' ') return false;
                int i = 2;
                while (i < line.Length && line[i] >= '0' && line[i] <= '9') i++;
                return i > 2 && i + 1 < line.Length && line[i] == '.' && line[i + 1] == ' ';
            }

            private static bool BlockMatches(List<string> lines, int s, int e, string q, bool riskOnly)
            {
                bool hasRisk = !riskOnly, hasQ = (q.Length == 0);
                for (int i = s; i < e; i++)
                {
                    string ln = lines[i];
                    if (!hasRisk && (ln.IndexOf("[JAVA", StringComparison.Ordinal) >= 0 || ln.IndexOf("[LUA + JAVA", StringComparison.Ordinal) >= 0 || ln.IndexOf("[CHECK: ", StringComparison.Ordinal) >= 0 || ln.IndexOf("[ALERT: ", StringComparison.Ordinal) >= 0)) hasRisk = true;
                    if (!hasQ && ln.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) hasQ = true;
                    if (hasRisk && hasQ) return true;
                }
                return false;
            }

            private static string ApplyTextFilter(string rawText, string rawQuery, bool riskOnly, out int shownCount, out int totalCount)
            {
                shownCount = 0; totalCount = 0;
                if (string.IsNullOrEmpty(rawText)) return string.Empty;
                string q = (rawQuery ?? string.Empty).Trim();
                bool filtering = q.Length > 0 || riskOnly;
                List<string> lines = new List<string>(rawText.Replace("\r\n", "\n").Split('\n'));
                int n = lines.Count, firstMod = -1;
                for (int i = 0; i < n; i++) { if (IsModStartLine(lines[i])) { firstMod = i; break; } }
                if (firstMod < 0) return rawText;

                StringBuilder sb = filtering ? new StringBuilder(Math.Max(256, rawText.Length / 2)) : null;
                string pendingSection = null;
                if (filtering)
                {
                    for (int i = 0; i < firstMod; i++)
                    {
                        if (lines[i].StartsWith("--- ", StringComparison.Ordinal)) pendingSection = lines[i];
                        else sb.Append(lines[i]).Append("\r\n");
                    }
                }
                int idx = firstMod;
                while (idx < n)
                {
                    string ln = lines[idx];
                    if (ln.StartsWith("=== ", StringComparison.Ordinal)) { if (filtering) sb.Append(ln).Append("\r\n"); idx++; continue; }
                    if (ln.StartsWith("--- ", StringComparison.Ordinal)) { pendingSection = ln; idx++; continue; }
                    if (!IsModStartLine(ln)) { idx++; continue; }
                    int end = idx + 1;
                    while (end < n && lines[end].Length > 0 && !IsModStartLine(lines[end]) && !lines[end].StartsWith("=== ", StringComparison.Ordinal) && !lines[end].StartsWith("--- ", StringComparison.Ordinal)) end++;
                    totalCount++;
                    if (!filtering || BlockMatches(lines, idx, end, q, riskOnly))
                    {
                        shownCount++;
                        if (filtering)
                        {
                            if (pendingSection != null) { if (sb.Length > 0) sb.Append("\r\n"); sb.Append(pendingSection).Append("\r\n"); pendingSection = null; }
                            for (int j = idx; j < end; j++) sb.Append(lines[j]).Append("\r\n");
                            if (end < n && lines[end].Length == 0) sb.Append("\r\n");
                        }
                    }
                    idx = end;
                }
                if (!filtering) return rawText;
                if (shownCount == 0) sb.Append("  (No matching entries for current filter.)\r\n");
                return sb.ToString();
            }

            private void RenderTextAsRtf(string safeText, int restoreTopLine)
            {
                int fsHalfPts = Math.Max(12, (int)Math.Round(_normalFont.SizeInPoints * 2.0f));
                bool recentOnly = (_lastActiveTab == ViewerTab.RecentDisk);
                _logBox.UpdatedLineOnly = recentOnly;
                _logBox.Rtf = BuildRtf(safeText, _normalFont.Name, fsHalfPts, _darkMode, recentOnly);
                _logBox.CachedLiveText = _logBox.Text;
                _logBox.Select(0, 0);
                if (restoreTopLine > 0) ScrollToTopLine(restoreTopLine); else _logBox.ScrollToCaret();
            }

            private static void AppendRtfColorDef(StringBuilder sb, Color c) { sb.Append(@"\red").Append(c.R).Append(@"\green").Append(c.G).Append(@"\blue").Append(c.B).Append(';'); }
            private static bool LineStartsWith(string text, int s, int e, string p) { return (e - s) >= p.Length && string.Compare(text, s, p, 0, p.Length, StringComparison.Ordinal) == 0; }
            private static int MatchKnownTagColor(string t, int s, int e, out bool bold)
            {
                bold = false; int len = e - s;
                if (len < 5) return 0;
                if (len == 5 && string.Compare(t, s, "[LUA]", 0, 5, StringComparison.Ordinal) == 0) return 4;
                if ((len >= 9 && string.Compare(t, s, "[CHECK: ", 0, 8, StringComparison.Ordinal) == 0) || (len >= 9 && string.Compare(t, s, "[ALERT: ", 0, 8, StringComparison.Ordinal) == 0)) { bold = true; return 7; }
                if (len == 16 && string.Compare(t, s, "[JAVA Framework]", 0, 16, StringComparison.Ordinal) == 0) { bold = true; return 6; }
                if ((len == 6 && string.Compare(t, s, "[JAVA]", 0, 6, StringComparison.Ordinal) == 0) ||
                    (len == 12 && string.Compare(t, s, "[JAVA / FJL]", 0, 12, StringComparison.Ordinal) == 0) ||
                    (len == 20 && string.Compare(t, s, "[JAVA / ZombieBuddy]", 0, 20, StringComparison.Ordinal) == 0) ||
                    (len == 12 && string.Compare(t, s, "[LUA + JAVA]", 0, 12, StringComparison.Ordinal) == 0) ||
                    (len == 16 && string.Compare(t, s, "[LUA + JAVA/FJL]", 0, 16, StringComparison.Ordinal) == 0) ||
                    (len == 15 && string.Compare(t, s, "[LUA + JAVA/ZB]", 0, 15, StringComparison.Ordinal) == 0)) { bold = true; return 5; }
                return 0;
            }
            private static void AppendRtfWithTags(StringBuilder sb, string t, int s, int e, string baseCmd)
            {
                int pos = s;
                while (pos < e)
                {
                    int o = t.IndexOf('[', pos, e - pos);
                    if (o < 0) { AppendRtfEscaped(sb, t, pos, e); break; }
                    int c = t.IndexOf(']', o + 1, e - o - 1);
                    if (c < 0) { AppendRtfEscaped(sb, t, pos, e); break; }
                    bool bold; int cf = MatchKnownTagColor(t, o, c + 1, out bold);
                    if (cf > 0)
                    {
                        if (o > pos) AppendRtfEscaped(sb, t, pos, o);
                        sb.Append(bold ? @"\b\cf" : @"\cf").Append(cf).Append(' ');
                        AppendRtfEscaped(sb, t, o, c + 1);
                        sb.Append(bold ? @"\b0" : string.Empty).Append(baseCmd);
                        pos = c + 1;
                    }
                    else { AppendRtfEscaped(sb, t, pos, o + 1); pos = o + 1; }
                }
            }
            private static bool IsMutedMetaLine(string t, int s, int e)
            {
                return LineStartsWith(t, s, e, "     Updated: ") || LineStartsWith(t, s, e, "     Local: ") ||
                       LineStartsWith(t, s, e, "Data source:") || LineStartsWith(t, s, e, "Mod titles:") ||
                       LineStartsWith(t, s, e, "Timestamps:") || LineStartsWith(t, s, e, "Checked at:") ||
                       LineStartsWith(t, s, e, "TLS mode:") || LineStartsWith(t, s, e, "Summary:") ||
                       LineStartsWith(t, s, e, "Tag guide:");
            }
            private static string BuildRtf(string text, string fontName, int fsHalfPts, bool dark, bool updatedLineOnly)
            {
                StringBuilder sb = new StringBuilder(text.Length + (text.Length / 2) + 320);
                sb.Append(@"{\rtf1\ansi\deff0{\fonttbl{\f0\fnil\fcharset0 ");
                AppendRtfEscaped(sb, fontName, 0, fontName.Length);
                sb.Append(@";}}{\colortbl;");
                AppendRtfColorDef(sb, dark ? DarkTextFg : LightTextFg);
                AppendRtfColorDef(sb, dark ? DarkLinkFg : LightLinkFg);
                AppendRtfColorDef(sb, dark ? DarkChangelogLinkFg : LightChangelogLinkFg);
                AppendRtfColorDef(sb, dark ? DarkLuaFg : LightLuaFg);
                AppendRtfColorDef(sb, dark ? DarkJavaFg : LightJavaFg);
                AppendRtfColorDef(sb, dark ? DarkFrameworkFg : LightFrameworkFg);
                AppendRtfColorDef(sb, dark ? DarkWarnFg : LightWarnFg);
                AppendRtfColorDef(sb, dark ? DarkHeaderFg : LightHeaderFg);
                AppendRtfColorDef(sb, dark ? DarkMutedFg : LightMutedFg);
                AppendRtfColorDef(sb, dark ? DarkFolderLinkFg : LightFolderLinkFg);
                sb.Append(@"}\viewkind4\uc1\pard\tx1440\tx2700\f0\fs").Append(fsHalfPts).Append(@"\cf1 ");
                int len = text.Length, ls = 0;
                while (ls < len)
                {
                    int nl = text.IndexOf('\n', ls); bool hasNl = nl >= 0; int ce = hasNl ? nl : len;
                    if (ce > ls && text[ce - 1] == '\r') ce--;
                    if (LineStartsWith(text, ls, ce, "=== ") || LineStartsWith(text, ls, ce, "--- "))
                    { sb.Append(@"\b\cf8 "); AppendRtfEscaped(sb, text, ls, ce); sb.Append(@"\b0\cf1 "); }
                    else
                    {
                        bool muted = IsMutedMetaLine(text, ls, ce); string bCmd = muted ? @"\cf9 " : @"\cf1 ";
                        if (muted) sb.Append(@"\cf9 ");
                        int ns, ne, cs, cle, fs, fle; ulong dw;
                        if (TryFindLinkSpansOnLine(text, ls, ce, updatedLineOnly, out ns, out ne, out cs, out cle, out fs, out fle, out dw))
                        {
                            AppendRtfWithTags(sb, text, ls, ns, bCmd);
                            sb.Append(@"\cf2\ul ").Append(text, ns, ne - ns).Append(@"\ul0").Append(bCmd);
                            int pos = ne;
                            if (cle > cs)
                            {
                                AppendRtfEscaped(sb, text, pos, cs);
                                sb.Append(@"\cf3\ul ").Append(text, cs, cle - cs).Append(@"\ul0").Append(bCmd);
                                pos = cle;
                            }
                            if (fle > fs)
                            {
                                AppendRtfEscaped(sb, text, pos, fs);
                                sb.Append(@"\cf10\ul ").Append(text, fs, fle - fs).Append(@"\ul0").Append(bCmd);
                                pos = fle;
                            }
                            if (pos < ce) AppendRtfEscaped(sb, text, pos, ce);
                        }
                        else AppendRtfWithTags(sb, text, ls, ce, bCmd);
                        if (muted) sb.Append(@"\cf1 ");
                    }
                    if (hasNl) { sb.Append("\\par\r\n"); ls = nl + 1; } else break;
                }
                sb.Append('}'); return sb.ToString();
            }

            private static void AppendRtfEscaped(StringBuilder sb, string text, int start, int end)
            {
                for (int i = start; i < end; i++)
                {
                    char c = text[i];
                    if (c == '\\') sb.Append(@"\\");
                    else if (c == '{') sb.Append(@"\{");
                    else if (c == '}') sb.Append(@"\}");
                    else if (c == '\t') sb.Append(@"\tab ");
                    else if (c >= 0x20 && c <= 0x7E) sb.Append(c);
                    else if (c != '\r')
                    {
                        sb.Append(@"\u").Append(unchecked((short)c)).Append('?');
                    }
                }
            }

            private static bool IsModStartSpan(string text, int start, int end)
            {
                if (end - start < 5 || text[start] != ' ' || text[start + 1] != ' ') return false;
                int i = start + 2;
                while (i < end && text[i] >= '0' && text[i] <= '9') i++;
                return i > start + 2 && i + 1 < end && text[i] == '.' && text[i + 1] == ' ';
            }

            private static bool TryFindIdSpanOnLine(string text, int start, int end, bool updatedLineOnly, out int ns, out int ne, out ulong wid)
            { int cs, ce, fs, fe; return TryFindLinkSpansOnLine(text, start, end, updatedLineOnly, out ns, out ne, out cs, out ce, out fs, out fe, out wid); }

            private static bool TryFindLinkSpansOnLine(string text, int start, int end, bool updatedLineOnly,
                                                       out int numStartOut, out int numEndOut,
                                                       out int clStartOut, out int clEndOut,
                                                       out int flStartOut, out int flEndOut,
                                                       out ulong widOut)
            {
                numStartOut = 0; numEndOut = 0; clStartOut = 0; clEndOut = 0; flStartOut = 0; flEndOut = 0; widOut = 0;
                if (updatedLineOnly) { if (!LineStartsWith(text, start, end, "     Updated: ")) return false; }
                else if (!IsModStartSpan(text, start, end)) return false;
                int searchEnd = end;
                while (searchEnd > start)
                {
                    int idx = text.LastIndexOf("ID: ", searchEnd - 1, searchEnd - start, StringComparison.Ordinal);
                    if (idx < 0) return false;
                    if (idx == start || text[idx - 1] == '(' || text[idx - 1] == ' ')
                    {
                        int ns = idx + 4, ne = ns;
                        while (ne < end && text[ne] >= '0' && text[ne] <= '9') ne++;
                        if (ne > ns)
                        {
                            int after = ne, cs = 0, ce = 0, fs = 0, fe = 0;
                            bool valid = (after == end);
                            if (!valid)
                            {
                                if (text[after] == ')') { after++; valid = (after == end); }
                                if (after < end && (end - after) >= ChangelogLinkSuffix.Length &&
                                    string.Compare(text, after, ChangelogLinkSuffix, 0, ChangelogLinkSuffix.Length, StringComparison.Ordinal) == 0)
                                {
                                    cs = after + 2;
                                    after += ChangelogLinkSuffix.Length;
                                    ce = after;
                                    valid = (after == end);
                                }
                                if (after < end && (end - after) == OpenFolderLinkSuffix.Length &&
                                    string.Compare(text, after, OpenFolderLinkSuffix, 0, OpenFolderLinkSuffix.Length, StringComparison.Ordinal) == 0)
                                {
                                    fs = after + 2;
                                    fe = end;
                                    after = end;
                                    valid = true;
                                }
                                if (after < end) valid = false;
                            }
                            ulong parsed;
                            if (valid && ulong.TryParse(text.Substring(ns, ne - ns), NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0)
                            { numStartOut = ns; numEndOut = ne; clStartOut = cs; clEndOut = ce; flStartOut = fs; flEndOut = fe; widOut = parsed; return true; }
                        }
                    }
                    searchEnd = idx;
                }
                return false;
            }

            private void OnLogMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
            {
                Point clientPt = _logBox.PointToClient(Cursor.Position);
                int charIdx = _logBox.ClientRectangle.Contains(clientPt)
                    ? _logBox.GetCharIndexFromPosition(clientPt)
                    : _logBox.SelectionStart;

                _contextMenuWid = FindWorkshopIdNearChar(_logBox.CachedLiveText, charIdx, _logBox.UpdatedLineOnly);
                bool hasId = _contextMenuWid > 0;

                string browserLabel = BrowserLauncher.GetSelectedLabel();
                ToolStripItem clBrowserItem = _logMenu.Items["clBrowser"];
                _openBrowserItem.Enabled = hasId;
                _openSteamItem.Enabled = hasId;
                _viewChangelogItem.Enabled = hasId;
                if (clBrowserItem != null) clBrowserItem.Enabled = hasId;
                _openFolderItem.Enabled = hasId;
                _copyIdItem.Enabled = hasId;
                if (hasId)
                {
                    string idStr = _contextMenuWid.ToString(CultureInfo.InvariantCulture);
                    _openBrowserItem.Text = "Open ID " + idStr + " in " + browserLabel;
                    _openSteamItem.Text = "Open ID " + idStr + " in Steam";
                    _viewChangelogItem.Text = "Open Changelog in Steam (ID " + idStr + ")";
                    if (clBrowserItem != null) clBrowserItem.Text = "Open Changelog in " + browserLabel + " (ID " + idStr + ")";
                    _openFolderItem.Text = "Open Local Folder (ID " + idStr + ")";
                    _copyIdItem.Text = "Copy ID " + idStr;
                }
                else
                {
                    _openBrowserItem.Text = "Open in " + browserLabel;
                    _openSteamItem.Text = "Open in Steam";
                    _viewChangelogItem.Text = "Open Changelog in Steam";
                    if (clBrowserItem != null) clBrowserItem.Text = "Open Changelog in " + browserLabel;
                    _openFolderItem.Text = "Open Local Folder";
                    _copyIdItem.Text = "Copy Workshop ID";
                }
                _copySelItem.Enabled = _logBox.SelectionLength > 0;
            }

            private static ulong FindWorkshopIdNearChar(string text, int charIdx, bool updatedLineOnly)
            {
                if (string.IsNullOrEmpty(text)) return 0;
                if (charIdx < 0) charIdx = 0;
                if (charIdx > text.Length) charIdx = text.Length;

                int curStart = (charIdx > 0) ? text.LastIndexOf('\n', charIdx - 1) : -1;
                curStart = (curStart < 0) ? 0 : (curStart + 1);
                int curEnd = (charIdx < text.Length) ? text.IndexOf('\n', charIdx) : text.Length;
                if (curEnd < 0) curEnd = text.Length;

                int ns;
                int ne;
                ulong wid;
                if (TryFindIdSpanOnLine(text, curStart, curEnd, updatedLineOnly, out ns, out ne, out wid)) return wid;

                bool curBlank = true;
                for (int i = curStart; i < curEnd; i++)
                {
                    if (!char.IsWhiteSpace(text[i]))
                    {
                        curBlank = false;
                        break;
                    }
                }
                if (!curBlank && curEnd < text.Length)
                {
                    int nextStart = curEnd + 1;
                    int nextEnd = text.IndexOf('\n', nextStart);
                    if (nextEnd < 0) nextEnd = text.Length;
                    if (TryFindIdSpanOnLine(text, nextStart, nextEnd, updatedLineOnly, out ns, out ne, out wid)) return wid;
                }

                int walkStart = curStart;
                for (int steps = 0; steps < 1024 && walkStart > 0; steps++)
                {
                    int prevEnd = walkStart - 1;
                    int prevStart = (prevEnd > 0) ? text.LastIndexOf('\n', prevEnd - 1) : -1;
                    prevStart = (prevStart < 0) ? 0 : (prevStart + 1);
                    if (prevEnd <= prevStart) break;

                    if (TryFindIdSpanOnLine(text, prevStart, prevEnd, updatedLineOnly, out ns, out ne, out wid)) return wid;

                    int prevLen = prevEnd - prevStart;
                    bool isContinuation =
                        (prevLen >= 9 && string.Compare(text, prevStart, "       - ", 0, 9, StringComparison.Ordinal) == 0) ||
                        (prevLen >= 12 && string.Compare(text, prevStart, "     Local: ", 0, 12, StringComparison.Ordinal) == 0);
                    if (!isContinuation) break;

                    walkStart = prevStart;
                }

                return 0;
            }

            private void PopulateBrowserMenu()
            {
                _browserMenu.Items.Clear();
                List<BrowserChoice> choices = BrowserLauncher.GetChoices();
                SyncBrowserButton();
                string selectedExe = BrowserLauncher.SelectedExePath;
                for (int i = 0; i < choices.Count; i++)
                {
                    BrowserChoice choice = choices[i];
                    ToolStripMenuItem item = new ToolStripMenuItem(choice.Name);
                    item.Checked = (string.IsNullOrEmpty(choice.ExePath) && string.IsNullOrEmpty(selectedExe)) ||
                                   (!string.IsNullOrEmpty(choice.ExePath) && string.Equals(choice.ExePath, selectedExe, StringComparison.OrdinalIgnoreCase));
                    item.Click += delegate
                    {
                        BrowserLauncher.Select(choice);
                        SyncBrowserButton();
                        ShowFeedback("Links will open in " + BrowserLauncher.GetSelectedLabel() + ".", false);
                    };
                    _browserMenu.Items.Add(item);
                }
            }

            private void SyncBrowserButton()
            {
                if (_browserBtn == null || _browserBtn.IsDisposed) return;
                string exe = BrowserLauncher.SelectedExePath;
                if (!string.IsNullOrEmpty(exe) && !File.Exists(exe))
                {
                    BrowserLauncher.Select(null);
                    exe = null;
                }
                string label = BrowserLauncher.GetSelectedCompactLabel();
                _browserBtn.Text = label + " \u25BE";

                Image nextIcon = string.IsNullOrEmpty(exe) ? null : BrowserLauncher.ExtractSmallIcon(exe, ScalePx(15));
                Image prevIcon = _browserBtnIcon;
                _browserBtnIcon = nextIcon;
                _browserBtn.Image = nextIcon;
                if (prevIcon != null) prevIcon.Dispose();
                _toolTip.SetToolTip(_browserBtn, "Browser for links when Steam is closed or via right-click (currently: " + BrowserLauncher.GetSelectedLabel() + ").");
            }

            private static string BuildWorkshopHttpsUrl(ulong wid, bool isChangelog)
            {
                string idStr = wid.ToString(CultureInfo.InvariantCulture);
                return isChangelog
                    ? (SteamChangelogUrlPrefix + idStr)
                    : ("https://steamcommunity.com/sharedfiles/filedetails/?id=" + idStr);
            }

            private void OpenWorkshopInBrowser(ulong wid, bool isChangelog)
            {
                if (wid == 0) return;
                _pendingFallbackWid = 0;
                _pendingFallbackUntilUtc = DateTime.MinValue;
                string url = BuildWorkshopHttpsUrl(wid, isChangelog);
                string usedName;
                bool ok = BrowserLauncher.OpenWorkshopUrl(url, out usedName);
                SyncBrowserButton();
                if (ok)
                    ShowFeedback("Opened in " + usedName + ".", false);
                else
                    ShowFeedback("Could not launch " + usedName + ".", true);
            }

            private void OpenWorkshopInSteamOrConfirm(ulong wid, bool isChangelog)
            {
                if (wid == 0) return;
                if (BrowserLauncher.IsSteamRunning())
                {
                    _pendingFallbackWid = 0;
                    _pendingFallbackUntilUtc = DateTime.MinValue;
                    string idStr = wid.ToString(CultureInfo.InvariantCulture);
                    string steamUrl = isChangelog
                        ? ("steam://openurl/" + SteamChangelogUrlPrefix + idStr)
                        : ("steam://url/CommunityFilePage/" + idStr);
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo();
                        psi.FileName = steamUrl;
                        psi.UseShellExecute = true;
                        using (Process proc = Process.Start(psi)) { }
                        return;
                    }
                    catch (Exception)
                    {
                        ShowFeedback("Could not open Steam link. Try right-click -> Open in " + BrowserLauncher.GetSelectedLabel() + ".", true);
                        return;
                    }
                }

                DateTime now = DateTime.UtcNow;
                if (_pendingFallbackWid == wid && _pendingFallbackIsChangelog == isChangelog && now <= _pendingFallbackUntilUtc)
                {
                    OpenWorkshopInBrowser(wid, isChangelog);
                    return;
                }

                _pendingFallbackWid = wid;
                _pendingFallbackIsChangelog = isChangelog;
                _pendingFallbackUntilUtc = now.AddSeconds(10);
                string label = BrowserLauncher.GetSelectedLabel();
                ShowFeedbackLevel("Steam isn't running - click again to open in " + label + ".", 1, 8000);
            }

            private void OpenModLocalFolder(ulong wid)
            {
                if (wid == 0 || _onOpenModFolder == null) return;
                if (!_onOpenModFolder(wid))
                {
                    ShowFeedback("Local folder not found for ID " + wid.ToString(CultureInfo.InvariantCulture) + ".", true);
                }
            }

            private void OnOpenWorkshopFolderClick(object sender, EventArgs e)
            {
                if (_onOpenWorkshopFolder != null && !_onOpenWorkshopFolder())
                {
                    ShowFeedback("Workshop folder could not be opened.", true);
                }
            }

            private void LayoutControls()
            {
                int pad = ScalePx(10);
                int topBtnH = ScalePx(28);
                int gap = ScalePx(6);
                int w1 = ScalePx(118);
                int w2 = ScalePx(160);
                int w3 = ScalePx(120);
                int w4 = ScalePx(156);

                int botGap = ScalePx(6);
                int copyBtnW = ScalePx(114);
                int workshopBtnW = ScalePx(110);
                int themeBtnW = ScalePx(80);
                int browserBtnW = ScalePx(112);
                int clearBtnW = ScalePx(88);
                int hideBtnW = ScalePx(84);
                int exitBtnW = ScalePx(66);
                int btnH = ScalePx(28);

                int w = ClientSize.Width;
                int h = ClientSize.Height;

                _historyBtn.SetBounds(pad, pad, w1, topBtnH);
                _recentBtn.SetBounds(pad + w1 + gap, pad, w2, topBtnH);
                _pendingBtn.SetBounds(pad + w1 + gap + w2 + gap, pad, w3, topBtnH);
                _recheckBtn.SetBounds(w - pad - w4, pad, w4, topBtnH);

                int fTop = pad + topBtnH + ScalePx(6), fH = ScalePx(22), fLblW = ScalePx(38);
                int fBoxW = Math.Min(ScalePx(240), Math.Max(ScalePx(120), w / 3)), fClrW = ScalePx(24), chkW = ScalePx(130);
                _filterLabel.SetBounds(pad, fTop, fLblW, fH);
                _filterFrame.SetBounds(pad + fLblW + ScalePx(4), fTop + ScalePx(1), fBoxW, fH - ScalePx(2));
                int xClr = pad + fLblW + ScalePx(4) + fBoxW + ScalePx(4); _filterClearBtn.SetBounds(xClr, fTop, fClrW, fH);
                int xChk = xClr + fClrW + ScalePx(10); _riskOnlyChk.SetBounds(xChk, fTop, chkW, fH);
                int xCnt = xChk + chkW + ScalePx(6); _filterCountLabel.SetBounds(xCnt, fTop, Math.Max(40, w - pad - xCnt), fH);
                int hintTop = fTop + fH + ScalePx(4);
                int hintH = ScalePx(18);
                LayoutHintRow();

                int editTop = hintTop + hintH + ScalePx(4);
                int editH = Math.Max(40, h - editTop - pad * 2 - btnH);
                _editorFrame.SetBounds(pad, editTop, Math.Max(40, w - pad * 2), editH);

                int yBtn = h - pad - btnH;
                _copyBtn.SetBounds(pad, yBtn, copyBtnW, btnH);
                _workshopBtn.SetBounds(pad + copyBtnW + botGap, yBtn, workshopBtnW, btnH);
                int xTheme = pad + copyBtnW + botGap + workshopBtnW + botGap;
                _themeBtn.SetBounds(xTheme, yBtn, themeBtnW, btnH);
                _browserBtn.SetBounds(xTheme + themeBtnW + botGap, yBtn, browserBtnW, btnH);

                int xExit = w - pad - exitBtnW;
                int xHide = xExit - botGap - hideBtnW;
                int xClear = xHide - botGap - clearBtnW;
                _exitBtn.SetBounds(xExit, yBtn, exitBtnW, btnH);
                _hideBtn.SetBounds(xHide, yBtn, hideBtnW, btnH);
                _clearBtn.SetBounds(xClear, yBtn, clearBtnW, btnH);
            }

            private void OnCopyIdClick(object sender, EventArgs e)
            {
                if (_contextMenuWid > 0)
                {
                    string idStr = _contextMenuWid.ToString(CultureInfo.InvariantCulture);
                    try
                    {
                        Clipboard.SetText(idStr);
                        ShowFeedback("Copied Workshop ID " + idStr + " to clipboard.", false);
                    }
                    catch (Exception)
                    {
                        ShowFeedback("Could not access clipboard.", true);
                    }
                }
            }

            private static string ExpandTabsForClipboard(string text)
            {
                if (string.IsNullOrEmpty(text) || text.IndexOf('\t') < 0) return text;
                StringBuilder sb = new StringBuilder(text.Length + 64);
                int col = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '\t')
                    {
                        int target = (col < 13) ? 14 : ((col < 30) ? 31 : (col + 1));
                        int spaces = Math.Max(1, target - col);
                        sb.Append(' ', spaces);
                        col += spaces;
                    }
                    else
                    {
                        sb.Append(c);
                        if (c == '\n' || c == '\r') col = 0;
                        else col++;
                    }
                }
                return sb.ToString();
            }

            private void OnCopySelectedClick(object sender, EventArgs e)
            {
                if (!string.IsNullOrEmpty(_logBox.SelectedText))
                {
                    string normalized = ExpandTabsForClipboard(
                        _logBox.SelectedText.Replace("\r\n", "\n").Replace("\n", "\r\n").Replace(ChangelogLinkSuffix, string.Empty).Replace(OpenFolderLinkSuffix, string.Empty)
                    );
                    try
                    {
                        Clipboard.SetText(normalized);
                        ShowFeedback("Selection copied to clipboard.", false);
                    }
                    catch (Exception)
                    {
                        ShowFeedback("Could not access clipboard.", true);
                    }
                }
            }

            private void OnCopyClick(object sender, EventArgs e)
            {
                if (string.IsNullOrEmpty(_displayText)) { ShowFeedback("Nothing to copy.", true); return; }
                try
                {
                    Clipboard.SetText(ExpandTabsForClipboard(_displayText.Replace(ChangelogLinkSuffix, string.Empty).Replace(OpenFolderLinkSuffix, string.Empty)));
                    bool flt = !string.IsNullOrEmpty(_filterBox.Text.Trim()) || _riskOnlyChk.Checked;
                    ShowFeedback(flt ? "Filtered list copied to clipboard." : "List copied to clipboard.", false);
                }
                catch (Exception)
                {
                    ShowFeedback("Could not access clipboard.", true);
                }
            }

            private void OnClearClick(object sender, EventArgs e)
            {
                if (_onClear != null) _onClear();
                _logBox.Focus();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _cooldownTimer.Stop(); _cooldownTimer.Dispose();
                    _filterTimer.Stop(); _filterTimer.Dispose();
                    _statusTimer.Stop(); _statusTimer.Dispose();
                    _logMenu.Dispose();
                    _browserBtn.Image = null;
                    if (_browserBtnIcon != null) { _browserBtnIcon.Dispose(); _browserBtnIcon = null; }
                    _browserMenu.Dispose();
                    _toolTip.Dispose();
                    _boldFont.Dispose();
                }
                base.Dispose(disposing);
                if (disposing && _normalFont != null)
                {
                    _normalFont.Dispose();
                }
            }
        }
        private sealed class BrowserChoice
        {
            public string Name;
            public string ExePath;
        }

        private static class BrowserLauncher
        {
            private const string DefaultLabel = "Default Browser";
            private const string AllowedWorkshopPrefix = "https://steamcommunity.com/sharedfiles/filedetails/";
            private static string _selectedExePath;
            private static string _selectedName = DefaultLabel;
            public static string SelectedExePath { get { return _selectedExePath; } }
            public static string GetSelectedLabel() { return string.IsNullOrEmpty(_selectedName) ? DefaultLabel : _selectedName; }
            public static string GetSelectedCompactLabel()
            {
                if (string.IsNullOrEmpty(_selectedExePath) || string.IsNullOrEmpty(_selectedName)) return "Pick Browser";
                string s = _selectedName.Trim();
                if (string.Equals(s, DefaultLabel, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, "System Default Browser", StringComparison.OrdinalIgnoreCase)) return "Pick Browser";
                string[] prefixes = new string[] { "Mozilla ", "Google ", "Microsoft " };
                for (int i = 0; i < prefixes.Length; i++)
                {
                    if (s.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase) && s.Length > prefixes[i].Length)
                        s = s.Substring(prefixes[i].Length).Trim();
                }
                string[] suffixes = new string[] { " Web Browser", " Browser" };
                for (int i = 0; i < suffixes.Length; i++)
                {
                    if (s.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase) && s.Length > suffixes[i].Length)
                        s = s.Substring(0, s.Length - suffixes[i].Length).Trim();
                }
                if (s.Length > 12) s = TruncateSafe(s, 11).TrimEnd() + "\u2026";
                return s.Length > 0 ? s : "Pick Browser";
            }
            public static Image ExtractSmallIcon(string exePath, int sizePx)
            {
                if (string.IsNullOrEmpty(exePath) || sizePx <= 0) return null;
                try
                {
                    using (Icon ico = Icon.ExtractAssociatedIcon(exePath))
                    {
                        if (ico == null) return null;
                        Bitmap bmp = new Bitmap(sizePx, sizePx);
                        try
                        {
                            using (Graphics g = Graphics.FromImage(bmp))
                            {
                                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                                g.Clear(Color.Transparent);
                                g.DrawIcon(ico, new Rectangle(0, 0, sizePx, sizePx));
                            }
                            return bmp;
                        }
                        catch (Exception)
                        {
                            bmp.Dispose();
                            return null;
                        }
                    }
                }
                catch (Exception) { return null; }
            }
            public static void Select(BrowserChoice choice)
            {
                if (choice == null || string.IsNullOrEmpty(choice.ExePath) || !File.Exists(choice.ExePath)) { _selectedExePath = null; _selectedName = DefaultLabel; return; }
                _selectedExePath = choice.ExePath; _selectedName = string.IsNullOrEmpty(choice.Name) ? DefaultLabel : choice.Name;
            }
            public static bool IsSteamRunning()
            {
                Process[] procs = null;
                try { procs = Process.GetProcessesByName("steam"); return procs != null && procs.Length > 0; }
                catch (Exception) { return false; }
                finally { if (procs != null) for (int i = 0; i < procs.Length; i++) try { procs[i].Dispose(); } catch (Exception) { } }
            }
            public static List<BrowserChoice> GetChoices()
            {
                List<BrowserChoice> list = new List<BrowserChoice>();
                BrowserChoice def = new BrowserChoice(); def.Name = "System Default Browser"; def.ExePath = null; list.Add(def);
                Dictionary<string, bool> seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                CollectFromRoot(Registry.CurrentUser, @"SOFTWARE\Clients\StartMenuInternet", list, seen);
                CollectFromRoot(Registry.LocalMachine, @"SOFTWARE\Clients\StartMenuInternet", list, seen);
                CollectFromRoot(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet", list, seen);
                if (!string.IsNullOrEmpty(_selectedExePath) && !seen.ContainsKey(_selectedExePath)) { _selectedExePath = null; _selectedName = DefaultLabel; }
                return list;
            }
            private static void CollectFromRoot(RegistryKey root, string subPath, List<BrowserChoice> list, Dictionary<string, bool> seen)
            {
                try
                {
                    using (RegistryKey parent = root.OpenSubKey(subPath, false))
                    {
                        if (parent == null) return;
                        string[] names = parent.GetSubKeyNames();
                        for (int i = 0; i < names.Length; i++)
                        {
                            try
                            {
                                using (RegistryKey bk = parent.OpenSubKey(names[i], false))
                                {
                                    if (bk == null) continue;
                                    string dispName = SanitizeDisplayText(bk.GetValue(null) as string, 64);
                                    if (string.IsNullOrEmpty(dispName)) dispName = SanitizeDisplayText(names[i], 64);
                                    if (string.IsNullOrEmpty(dispName)) continue;
                                    using (RegistryKey ck = bk.OpenSubKey(@"shell\open\command", false))
                                    {
                                        if (ck == null) continue;
                                        string exe = ExtractExePath(ck.GetValue(null) as string);
                                        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) continue;
                                        string fullExe = Path.GetFullPath(exe);
                                        if (seen.ContainsKey(fullExe)) continue;
                                        string exeFile = Path.GetFileName(fullExe);
                                        if (string.Equals(exeFile, "iexplore.exe", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(names[i], "IEXPLORE.EXE", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(dispName, "Internet Explorer", StringComparison.OrdinalIgnoreCase)) continue;
                                        seen[fullExe] = true;
                                        BrowserChoice bc = new BrowserChoice(); bc.Name = dispName; bc.ExePath = fullExe; list.Add(bc);
                                    }
                                }
                            }
                            catch (Exception) { }
                        }
                    }
                }
                catch (Exception) { }
            }
            private static string ExtractExePath(string rawCmd)
            {
                if (string.IsNullOrEmpty(rawCmd)) return null;
                string s = rawCmd.Trim(); string exe = null;
                if (s[0] == '"') { int endQ = s.IndexOf('"', 1); if (endQ <= 1) return null; exe = s.Substring(1, endQ - 1).Trim(); }
                else
                {
                    int search = 0;
                    while (search < s.Length)
                    {
                        int exeIdx = s.IndexOf(".exe", search, StringComparison.OrdinalIgnoreCase);
                        if (exeIdx < 0) return null;
                        int after = exeIdx + 4;
                        if (after == s.Length || char.IsWhiteSpace(s[after])) { exe = s.Substring(0, after).Trim(); break; }
                        search = after;
                    }
                }
                if (string.IsNullOrEmpty(exe) || !Path.IsPathRooted(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || exe.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
                return exe;
            }
            private static bool IsSafeWorkshopUrl(string url)
            {
                if (string.IsNullOrEmpty(url) || !url.StartsWith(AllowedWorkshopPrefix, StringComparison.Ordinal)) return false;
                for (int i = 0; i < url.Length; i++) { char c = url[i]; if (c <= ' ' || c == '"' || c == '\'' || c >= 0x7F) return false; }
                return true;
            }
            public static bool OpenWorkshopUrl(string url, out string usedName)
            {
                usedName = GetSelectedLabel();
                if (!IsSafeWorkshopUrl(url)) return false;
                string exe = _selectedExePath;
                if (!string.IsNullOrEmpty(exe) && !File.Exists(exe)) { _selectedExePath = null; _selectedName = DefaultLabel; usedName = DefaultLabel; exe = null; }
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    if (string.IsNullOrEmpty(exe)) { psi.FileName = url; psi.UseShellExecute = true; }
                    else { psi.FileName = exe; psi.Arguments = "\"" + url + "\""; psi.UseShellExecute = false; }
                    using (Process proc = Process.Start(psi)) { } return true;
                }
                catch (Exception) { return false; }
            }
        }

        private static class SteamWebApi
        {
            private static string ExtractNegotiatedTlsLabel(Stream stream)
            {
                try
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    Stream cur = stream;
                    for (int hop = 0; hop < 4 && cur != null; hop++)
                    {
                        PropertyInfo connProp = cur.GetType().GetProperty("Connection", flags);
                        if (connProp != null)
                        {
                            object conn = connProp.GetValue(cur, null);
                            if (conn == null) return null;
                            PropertyInfo secProp = conn.GetType().GetProperty("UsingSecureStream", flags);
                            if (secProp == null || !(bool)secProp.GetValue(conn, null)) return null;
                            PropertyInfo netProp = conn.GetType().GetProperty("NetworkStream", flags);
                            if (netProp == null) return null;
                            object tlsStream = netProp.GetValue(conn, null);
                            if (tlsStream == null) return null;
                            FieldInfo workerField = tlsStream.GetType().GetField("m_Worker", flags);
                            if (workerField == null) return null;
                            object worker = workerField.GetValue(tlsStream);
                            if (worker == null) return null;
                            PropertyInfo protoProp = worker.GetType().GetProperty("SslProtocol", flags);
                            if (protoProp == null) return null;
                            object protoVal = protoProp.GetValue(worker, null);
                            if (protoVal == null) return null;
                            int code = Convert.ToInt32(protoVal, CultureInfo.InvariantCulture);
                            if (code == 12288) return "TLS 1.3";
                            if (code == 3072) return "TLS 1.2";
                            if (code == 768) return "TLS 1.1";
                            if (code == 192) return "TLS 1.0";
                            if (code == 48) return "SSL 3.0";
                            return null;
                        }
                        PropertyInfo baseProp = cur.GetType().GetProperty("BaseStream", BindingFlags.Instance | BindingFlags.Public);
                        if (baseProp == null) break;
                        cur = baseProp.GetValue(cur, null) as Stream;
                    }
                }
                catch (Exception) { }
                return null;
            }

            public static List<SteamWorkshopItem> QueryPublishedFileDetails(List<ulong> ids, out string error, out bool rateLimited, out string negotiatedTls)
            {
                error = null;
                rateLimited = false;
                negotiatedTls = null;
                List<SteamWorkshopItem> items = new List<SteamWorkshopItem>();
                if (ids == null || ids.Count == 0) return items;

                StringBuilder postBody = new StringBuilder();
                postBody.Append("itemcount=").Append(ids.Count);
                for (int i = 0; i < ids.Count; i++)
                {
                    postBody.Append("&publishedfileids[").Append(i).Append("]=").Append(ids[i]);
                }

                byte[] payload = Encoding.ASCII.GetBytes(postBody.ToString());
                string json = null;

                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(SteamDetailsUrl);
                    req.Method = "POST";
                    req.ContentType = "application/x-www-form-urlencoded";
                    req.UserAgent = "ZomboidModUpdateChecker/" + AppVersion;
                    req.AllowAutoRedirect = false;
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    req.Timeout = 10000;
                    req.ReadWriteTimeout = 10000;
                    req.ServicePoint.Expect100Continue = false;
                    req.ContentLength = payload.Length;

                    using (Stream reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(payload, 0, payload.Length);
                    }

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        if (resp.StatusCode != HttpStatusCode.OK)
                        {
                            int code = (int)resp.StatusCode;
                            if (code == 429) { rateLimited = true; error = "Steam rate limit reached (HTTP 429). Backing off for 5 minutes."; }
                            else if (code == 403) { rateLimited = true; error = "Steam API returned HTTP 403 (Forbidden). Backing off for 5 minutes."; }
                            else error = "Steam API returned unexpected HTTP " + code + " (" + SanitizeDisplayText(resp.StatusDescription, 127) + ").";
                            return items;
                        }

                        using (Stream respStream = resp.GetResponseStream())
                        {
                            if (respStream != null)
                            {
                                negotiatedTls = ExtractNegotiatedTlsLabel(respStream);
                                using (StreamReader sr = new StreamReader(respStream, Encoding.UTF8))
                                {
                                    StringBuilder sb = new StringBuilder();
                                    char[] buf = new char[8192];
                                    int n;
                                    while ((n = sr.Read(buf, 0, buf.Length)) > 0)
                                    {
                                        if (sb.Length + n > MaxJsonChars)
                                        {
                                            error = "Steam API response exceeded safety size limit.";
                                            return items;
                                        }
                                        sb.Append(buf, 0, n);
                                    }
                                    json = sb.ToString();
                                }
                            }
                        }
                    }
                }
                catch (WebException ex)
                {
                    using (HttpWebResponse httpResp = ex.Response as HttpWebResponse)
                    {
                        if (httpResp != null && (int)httpResp.StatusCode == 429)
                        {
                            rateLimited = true;
                            error = "Steam rate limit reached (HTTP 429). Backing off for 5 minutes.";
                        }
                        else if (httpResp != null && (int)httpResp.StatusCode == 403)
                        {
                            rateLimited = true;
                            error = "Steam API returned HTTP 403 (Forbidden). Backing off for 5 minutes.";
                        }
                        else if (httpResp != null)
                        {
                            error = "Steam API returned HTTP " + ((int)httpResp.StatusCode) +
                                    " (" + SanitizeDisplayText(httpResp.StatusDescription, 127) + ").";
                        }
                        else
                        {
                            error = "Could not reach Steam Web API (" + ex.Message + ").";
                        }
                    }
                    return items;
                }
                catch (Exception ex)
                {
                    error = "Steam query failed (" + ex.Message + ").";
                    return items;
                }

                if (string.IsNullOrEmpty(json))
                {
                    error = "Steam API returned an empty response.";
                    return items;
                }

                try
                {
                    Dictionary<string, object> root = MiniJson.Parse(json) as Dictionary<string, object>;
                    Dictionary<string, object> responseObj = MiniJson.GetDict(root, "response");
                    List<object> details = MiniJson.GetList(responseObj, "publishedfiledetails");
                    if (details == null)
                    {
                        error = "Unexpected response format from Steam API.";
                        return items;
                    }

                    for (int i = 0; i < details.Count; i++)
                    {
                        Dictionary<string, object> d = details[i] as Dictionary<string, object>;
                        if (d == null) continue;

                        string idStr = MiniJson.GetString(d, "publishedfileid");
                        ulong wid;
                        if (!ulong.TryParse(idStr, NumberStyles.None, CultureInfo.InvariantCulture, out wid)) continue;

                        SteamWorkshopItem item = new SteamWorkshopItem();
                        item.Id = wid;
                        item.Result = MiniJson.GetLong(d, "result", 0);
                        long tu = MiniJson.GetLong(d, "time_updated", 0);
                        item.TimeUpdated = tu > 0 ? (ulong)tu : 0UL;
                        item.Title = SanitizeDisplayText(MiniJson.GetString(d, "title"), 127);
                        items.Add(item);
                    }
                }
                catch (Exception)
                {
                    error = "Failed to parse JSON response from Steam API.";
                }

                return items;
            }
        }

        private sealed class MiniJson
        {
            private const int MaxDepth = 64;
            private readonly string _json;
            private int _idx;

            private MiniJson(string json)
            {
                _json = json ?? string.Empty;
            }

            public static object Parse(string json)
            {
                if (string.IsNullOrEmpty(json)) return null;
                MiniJson p = new MiniJson(json);
                return p.ParseValue(0);
            }

            public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
            {
                if (d == null) return null;
                object v;
                if (d.TryGetValue(key, out v)) return v as Dictionary<string, object>;
                return null;
            }

            public static List<object> GetList(Dictionary<string, object> d, string key)
            {
                if (d == null) return null;
                object v;
                if (d.TryGetValue(key, out v)) return v as List<object>;
                return null;
            }

            public static string GetString(Dictionary<string, object> d, string key)
            {
                if (d == null) return null;
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return null;
                return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
            }

            public static long GetLong(Dictionary<string, object> d, string key, long fallback)
            {
                if (d == null) return fallback;
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return fallback;
                if (v is long) return (long)v;
                if (v is double)
                {
                    double dv = (double)v;
                    if (double.IsNaN(dv) || double.IsInfinity(dv) || dv < (double)long.MinValue || dv >= 9223372036854775808.0)
                    {
                        return fallback;
                    }
                    return (long)dv;
                }
                string s = v as string;
                long parsed;
                if (s != null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                {
                    return parsed;
                }
                return fallback;
            }

            private void SkipWs()
            {
                while (_idx < _json.Length && char.IsWhiteSpace(_json[_idx])) _idx++;
            }

            private object ParseValue(int depth)
            {
                if (depth > MaxDepth) return null;
                SkipWs();
                if (_idx >= _json.Length) return null;
                char ch = _json[_idx];
                if (ch == '{') return ParseObject(depth + 1);
                if (ch == '[') return ParseArray(depth + 1);
                if (ch == '"') return ParseString();
                if (ch == 't' && MatchWord("true")) return true;
                if (ch == 'f' && MatchWord("false")) return false;
                if (ch == 'n' && MatchWord("null")) return null;
                return ParseNumber();
            }

            private bool MatchWord(string word)
            {
                if (_idx + word.Length > _json.Length) return false;
                if (string.Compare(_json, _idx, word, 0, word.Length, StringComparison.Ordinal) == 0)
                {
                    _idx += word.Length;
                    return true;
                }
                return false;
            }

            private Dictionary<string, object> ParseObject(int depth)
            {
                Dictionary<string, object> dict = new Dictionary<string, object>(StringComparer.Ordinal);
                _idx++; // '{'
                while (_idx < _json.Length)
                {
                    SkipWs();
                    if (_idx >= _json.Length) break;
                    if (_json[_idx] == '}') { _idx++; break; }
                    if (_json[_idx] == ',') { _idx++; continue; }

                    int startIdx = _idx;
                    string key = (_json[_idx] == '"') ? ParseString() : null;
                    SkipWs();
                    if (_idx < _json.Length && _json[_idx] == ':') _idx++;
                    object val = ParseValue(depth);
                    if (key != null) dict[key] = val;
                    if (_idx == startIdx) _idx++;
                }
                return dict;
            }

            private List<object> ParseArray(int depth)
            {
                List<object> list = new List<object>();
                _idx++; // '['
                while (_idx < _json.Length)
                {
                    SkipWs();
                    if (_idx >= _json.Length) break;
                    if (_json[_idx] == ']') { _idx++; break; }
                    if (_json[_idx] == ',') { _idx++; continue; }

                    int startIdx = _idx;
                    list.Add(ParseValue(depth));
                    if (_idx == startIdx) _idx++;
                }
                return list;
            }

            private string ParseString()
            {
                SkipWs();
                if (_idx >= _json.Length || _json[_idx] != '"') return string.Empty;
                _idx++; // '"'
                StringBuilder sb = new StringBuilder();
                while (_idx < _json.Length)
                {
                    char c = _json[_idx++];
                    if (c == '"') break;
                    if (c == '\\' && _idx < _json.Length)
                    {
                        char esc = _json[_idx++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_idx + 4 <= _json.Length)
                                {
                                    ushort code;
                                    if (ushort.TryParse(_json.Substring(_idx, 4), NumberStyles.HexNumber,
                                        CultureInfo.InvariantCulture, out code))
                                    {
                                        sb.Append((char)code);
                                    }
                                    _idx += 4;
                                }
                                break;
                            default: sb.Append(esc); break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            private object ParseNumber()
            {
                int start = _idx;
                while (_idx < _json.Length)
                {
                    char c = _json[_idx];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                    {
                        _idx++;
                    }
                    else
                    {
                        break;
                    }
                }
                if (_idx == start)
                {
                    _idx++;
                    return null;
                }
                string s = _json.Substring(start, _idx - start);
                long lv;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv))
                {
                    return lv;
                }
                double dv;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
                {
                    return dv;
                }
                return 0L;
            }
        }

        private static class FileReaderHelper
        {
            public static string ReadAllTextSafe(string path, long maxBytes)
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            if (fs.Length > maxBytes) return null;
                            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true))
                            {
                                return sr.ReadToEnd();
                            }
                        }
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(100);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return null;
                    }
                }
                return null;
            }

            public static byte[] ReadAllBytesSafe(string path, long maxBytes, out bool oversized, out bool readError)
            {
                oversized = false;
                readError = false;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            if (fs.Length > maxBytes) { oversized = true; return null; }
                            int len = (int)fs.Length;
                            byte[] data = new byte[len];
                            int readTotal = 0;
                            while (readTotal < len)
                            {
                                int n = fs.Read(data, readTotal, len - readTotal);
                                if (n == 0) break;
                                readTotal += n;
                            }
                            if (readTotal != len) Array.Resize(ref data, readTotal);
                            return data;
                        }
                    }
                    catch (FileNotFoundException)
                    {
                        return null;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        return null;
                    }
                    catch (IOException)
                    {
                        if (attempt == 3) { readError = true; return null; }
                        Thread.Sleep(100);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        readError = true;
                        return null;
                    }
                }
                return null;
            }
        }

        private enum VdfTokenType
        {
            Eof = 0,
            LBrace,
            RBrace,
            String
        }

        private sealed class VdfTokenizer
        {
            private readonly string _text;
            private int _pos;

            public VdfTokenizer(string text)
            {
                _text = text ?? string.Empty;
                if (_text.Length > 0 && _text[0] == '\uFEFF')
                {
                    _pos = 1;
                }
            }

            private void SkipWsAndComments()
            {
                int len = _text.Length;
                while (_pos < len)
                {
                    char ch = _text[_pos];
                    if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\n')
                    {
                        _pos++;
                    }
                    else if (_pos + 1 < len && ch == '/' && _text[_pos + 1] == '/')
                    {
                        _pos += 2;
                        while (_pos < len && _text[_pos] != '\n') _pos++;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            public VdfTokenType Next(out string value)
            {
                SkipWsAndComments();
                if (_pos >= _text.Length)
                {
                    value = null;
                    return VdfTokenType.Eof;
                }

                char ch = _text[_pos];
                if (ch == '{')
                {
                    _pos++;
                    value = "{";
                    return VdfTokenType.LBrace;
                }
                if (ch == '}')
                {
                    _pos++;
                    value = "}";
                    return VdfTokenType.RBrace;
                }

                StringBuilder sb = new StringBuilder();
                if (ch == '"')
                {
                    _pos++;
                    while (_pos < _text.Length)
                    {
                        char cur = _text[_pos++];
                        if (cur == '"') break;
                        if (cur == '\\' && _pos < _text.Length)
                        {
                            char esc = _text[_pos++];
                            if (esc == 'n') cur = '\n';
                            else if (esc == 't') cur = '\t';
                            else cur = esc;
                        }
                        sb.Append(cur);
                    }
                }
                else
                {
                    while (_pos < _text.Length)
                    {
                        char cur = _text[_pos];
                        if (cur == ' ' || cur == '\t' || cur == '\r' || cur == '\n' ||
                            cur == '{' || cur == '}' || cur == '"')
                        {
                            break;
                        }
                        sb.Append(cur);
                        _pos++;
                    }
                }

                value = sb.ToString();
                return VdfTokenType.String;
            }
        }

        private static class SteamLocator
        {
            public static bool DetectPzPaths(string cliArg, out string workshopDir, out string acfPath, out string contentDir)
            {
                workshopDir = null;
                acfPath = null;
                contentDir = null;

                if (!string.IsNullOrEmpty(cliArg))
                {
                    string arg = NormalizePath(cliArg);
                    if (!string.IsNullOrEmpty(arg))
                    {
                        if (File.Exists(arg) &&
                            string.Equals(Path.GetFileName(arg), AcfFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            arg = Path.GetDirectoryName(arg);
                        }

                        if (!string.IsNullOrEmpty(arg))
                        {
                            string directAcf = Path.Combine(arg, AcfFileName);
                            if (File.Exists(directAcf))
                            {
                                workshopDir = arg;
                                acfPath = directAcf;
                                contentDir = Path.Combine(Path.Combine(arg, "content"), PzAppId);
                                return true;
                            }
                            string ws;
                            string acf;
                            string content;
                            int dummyScore;
                            DateTime dummyMtime;
                            if (EvaluateLibraryRoot(arg, false, out ws, out acf, out content, out dummyScore, out dummyMtime))
                            {
                                workshopDir = ws;
                                acfPath = acf;
                                contentDir = content;
                                return true;
                            }
                        }
                    }
                }

                string steamPath = ReadSteamRegPath(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath");
                if (steamPath == null) steamPath = ReadSteamRegPath(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
                if (steamPath == null) steamPath = ReadSteamRegPath(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath");
                if (steamPath == null) steamPath = @"C:\Program Files (x86)\Steam";

                Dictionary<string, bool> candidates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                string vdfConfig = Path.Combine(Path.Combine(steamPath, "config"), "libraryfolders.vdf");
                string vdfApps = Path.Combine(Path.Combine(steamPath, "steamapps"), "libraryfolders.vdf");

                CollectLibrariesFromVdf(vdfConfig, candidates);
                CollectLibrariesFromVdf(vdfApps, candidates);
                if (!candidates.ContainsKey(steamPath))
                {
                    candidates[steamPath] = false;
                }

                int bestScore = -1;
                DateTime bestMtime = DateTime.MinValue;

                foreach (KeyValuePair<string, bool> kvp in candidates)
                {
                    string ws;
                    string acf;
                    string content;
                    int score;
                    DateTime mtime;
                    if (EvaluateLibraryRoot(kvp.Key, kvp.Value, out ws, out acf, out content, out score, out mtime))
                    {
                        if (score > bestScore || (score == bestScore && mtime > bestMtime))
                        {
                            bestScore = score;
                            bestMtime = mtime;
                            workshopDir = ws;
                            acfPath = acf;
                            contentDir = content;
                        }
                    }
                }

                return bestScore >= 0;
            }

            private static string NormalizePath(string path)
            {
                if (string.IsNullOrEmpty(path)) return null;
                string s = path.Trim().Replace('/', '\\');
                while (s.Length > 3 && s.EndsWith("\\", StringComparison.Ordinal))
                {
                    s = s.Substring(0, s.Length - 1);
                }
                return s;
            }

            private static string ReadSteamRegPath(RegistryKey root, string subKeyPath, string valueName)
            {
                try
                {
                    using (RegistryKey key = root.OpenSubKey(subKeyPath, false))
                    {
                        if (key == null) return null;
                        object val = key.GetValue(valueName);
                        string path = val as string;
                        path = NormalizePath(path);
                        if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                        {
                            return path;
                        }
                    }
                }
                catch (Exception) { }
                return null;
            }

            private static bool EvaluateLibraryRoot(string libRoot, bool hasAppInVdf,
                                                    out string workshopDir, out string acfPath, out string contentDir,
                                                    out int score, out DateTime acfMtimeUtc)
            {
                workshopDir = null;
                acfPath = null;
                contentDir = null;
                score = -1;
                acfMtimeUtc = DateTime.MinValue;

                if (string.IsNullOrEmpty(libRoot) || !Directory.Exists(libRoot)) return false;

                string steamapps = Path.Combine(libRoot, "steamapps");
                string ws = Path.Combine(steamapps, "workshop");
                string acf = Path.Combine(ws, AcfFileName);
                string content = Path.Combine(Path.Combine(ws, "content"), PzAppId);
                string manifest = Path.Combine(steamapps, "appmanifest_" + PzAppId + ".acf");

                bool hasAcf = File.Exists(acf);
                bool hasManifest = File.Exists(manifest);
                bool hasWsDir = Directory.Exists(ws);

                if (hasManifest && hasAcf)
                {
                    score = hasAppInVdf ? 40 : 30;
                }
                else if (hasManifest && hasWsDir)
                {
                    score = 20;
                }
                else if (hasAcf)
                {
                    score = 10;
                }
                else
                {
                    return false;
                }

                if (hasAcf)
                {
                    try
                    {
                        acfMtimeUtc = File.GetLastWriteTimeUtc(acf);
                    }
                    catch (Exception) { }
                }

                workshopDir = ws;
                acfPath = acf;
                contentDir = content;
                return true;
            }

            private static void CollectLibrariesFromVdf(string vdfPath, Dictionary<string, bool> candidates)
            {
                if (!File.Exists(vdfPath)) return;
                string text = FileReaderHelper.ReadAllTextSafe(vdfPath, 4L * 1024L * 1024L);
                if (text == null) return;

                VdfTokenizer tz = new VdfTokenizer(text);
                int depth = 0;
                int appsDepth = -1;
                string curLibPath = null;
                bool curHasApp = false;
                string pendingKey = null;
                bool hasKey = false;

                string tok;
                VdfTokenType t;
                while ((t = tz.Next(out tok)) != VdfTokenType.Eof)
                {
                    if (t == VdfTokenType.LBrace)
                    {
                        depth++;
                        if (depth == 2)
                        {
                            curLibPath = null;
                            curHasApp = false;
                            appsDepth = -1;
                        }
                        else if (depth == 3 && hasKey &&
                                 string.Equals(pendingKey, "apps", StringComparison.OrdinalIgnoreCase))
                        {
                            appsDepth = 3;
                        }
                        hasKey = false;
                    }
                    else if (t == VdfTokenType.RBrace)
                    {
                        if (depth == 2 && !string.IsNullOrEmpty(curLibPath))
                        {
                            bool prev;
                            if (candidates.TryGetValue(curLibPath, out prev))
                            {
                                candidates[curLibPath] = prev || curHasApp;
                            }
                            else
                            {
                                candidates[curLibPath] = curHasApp;
                            }
                            curLibPath = null;
                        }
                        else if (depth == appsDepth)
                        {
                            appsDepth = -1;
                        }
                        hasKey = false;
                        if (depth > 0) depth--;
                    }
                    else if (t == VdfTokenType.String)
                    {
                        if (!hasKey)
                        {
                            pendingKey = tok;
                            hasKey = true;
                        }
                        else
                        {
                            if (depth == 2 && string.Equals(pendingKey, "path", StringComparison.OrdinalIgnoreCase))
                            {
                                curLibPath = NormalizePath(tok);
                            }
                            else if (depth == appsDepth && string.Equals(pendingKey, PzAppId, StringComparison.Ordinal))
                            {
                                curHasApp = true;
                            }
                            hasKey = false;
                        }
                    }
                }
            }
        }

        private static class AcfParser
        {
            public static bool TryParseInstalled(string acfPath, long maxBytes, out Dictionary<ulong, ModEntry> result)
            {
                result = new Dictionary<ulong, ModEntry>();
                if (!File.Exists(acfPath)) return false;

                string text = FileReaderHelper.ReadAllTextSafe(acfPath, maxBytes);
                if (text == null) return false;

                VdfTokenizer tz = new VdfTokenizer(text);
                int depth = 0;
                int installedDepth = -1;
                bool closedInstalled = false;

                ModEntry curMod = null;
                string pendingKey = null;
                bool hasKey = false;

                string tok;
                VdfTokenType t;
                while ((t = tz.Next(out tok)) != VdfTokenType.Eof)
                {
                    if (t == VdfTokenType.LBrace)
                    {
                        depth++;
                        if (hasKey)
                        {
                            if (installedDepth < 0 && depth == 2 &&
                                string.Equals(pendingKey, "WorkshopItemsInstalled", StringComparison.OrdinalIgnoreCase))
                            {
                                installedDepth = depth;
                            }
                            else if (installedDepth == 2 && depth == 3)
                            {
                                ulong wid;
                                if (ulong.TryParse(pendingKey, NumberStyles.None, CultureInfo.InvariantCulture, out wid))
                                {
                                    curMod = new ModEntry();
                                    curMod.Id = wid;
                                }
                            }
                            hasKey = false;
                        }
                    }
                    else if (t == VdfTokenType.RBrace)
                    {
                        if (curMod != null && depth == 3)
                        {
                            result[curMod.Id] = curMod;
                            curMod = null;
                        }
                        else if (installedDepth == 2 && depth == 2)
                        {
                            closedInstalled = true;
                            depth--;
                            break;
                        }
                        hasKey = false;
                        if (depth > 0) depth--;
                    }
                    else if (t == VdfTokenType.String)
                    {
                        if (!hasKey)
                        {
                            pendingKey = tok;
                            hasKey = true;
                        }
                        else
                        {
                            if (curMod != null && depth == 3)
                            {
                                if (string.Equals(pendingKey, "manifest", StringComparison.OrdinalIgnoreCase))
                                {
                                    ulong m;
                                    if (ulong.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out m)) curMod.Manifest = m;
                                }
                                else if (string.Equals(pendingKey, "timeupdated", StringComparison.OrdinalIgnoreCase))
                                {
                                    ulong tu;
                                    if (ulong.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out tu)) curMod.TimeUpdated = tu;
                                }
                            }
                            hasKey = false;
                        }
                    }
                }

                return closedInstalled;
            }
        }

        private static class B42ModInfoResolver
        {
            private sealed class ParsedModInfo
            {
                public string Name;
                public string Id;
                public bool IsZombieBuddyId;
                public bool RequiresZombieBuddy;
                public bool RequiresFjl;
                public bool HasJavaKeys;
                public bool ModInfoOversized;
                public List<string> JavaJarFiles;
                public List<string> JavaPkgNames;
                public List<string> JavaPreloads;
            }

            public static string FormatSubModTag(ModRiskKind kind)
            {
                return FormatSubModTag(kind, null);
            }

            public static string FormatSubModTag(ModRiskKind kind, string flagNote)
            {
                if (!string.IsNullOrEmpty(flagNote) &&
                    (kind == ModRiskKind.WarnNativeBinary ||
                     kind == ModRiskKind.WarnUndeclaredBinary ||
                     kind == ModRiskKind.WarnScanLimitReached))
                {
                    return flagNote;
                }
                switch (kind)
                {
                    case ModRiskKind.JavaFjl:
                        return "[JAVA / FJL]";
                    case ModRiskKind.JavaZombieBuddy:
                        return "[JAVA / ZombieBuddy]";
                    case ModRiskKind.JavaFramework:
                        return "[JAVA Framework]";
                    case ModRiskKind.WarnRequiresFjlNoJar:
                        return "[CHECK: Uses FJL (no JAR in this folder)]";
                    case ModRiskKind.WarnRequiresZbNoJar:
                        return "[CHECK: Uses ZombieBuddy (no JAR in this folder)]";
                    case ModRiskKind.WarnUndeclaredBinary:
                        return "[CHECK: Contains unlisted .jar/.class file]";
                    case ModRiskKind.WarnScanLimitReached:
                        return "[CHECK: Very large folder - partial scan only]";
                    case ModRiskKind.WarnReparsePoint:
                        return "[CHECK: Contains linked folder/shortcut]";
                    case ModRiskKind.WarnNativeBinary:
                        return "[CHECK: Includes extra program/script file]";
                    case ModRiskKind.WarnSuspiciousJarPath:
                        return "[CHECK: mod.info JAR path points outside mod folder]";
                    case ModRiskKind.WarnModInfoTooLarge:
                        return "[CHECK: Unusually large mod.info (>256 KB)]";
                    case ModRiskKind.WarnUnreadablePath:
                        return "[CHECK: Could not read part of folder]";
                    default:
                        return "[LUA]";
                }
            }

            public static WorkshopMeta ResolveWorkshopMeta(string contentDir, ulong wid)
            {
                string idStr = wid.ToString(CultureInfo.InvariantCulture);
                string itemDir = Path.Combine(contentDir, idStr);
                string modsDir = Path.Combine(itemDir, "mods");

                WorkshopMeta meta = new WorkshopMeta();
                meta.MaxKind = ModRiskKind.None;

                if (SegmentIsReparsePoint(itemDir))
                { meta.MaxKind = ModRiskKind.WarnReparsePoint; meta.Tag = " " + FormatSubModTag(meta.MaxKind); meta.DisplayName = "Workshop #" + idStr + meta.Tag; return meta; }
                if (!Directory.Exists(modsDir))
                {
                    string fallbackNote;
                    ModRiskKind fallbackKind = InspectStrayBinaries(itemDir, null, wid, out fallbackNote);
                    if (fallbackKind != ModRiskKind.None) { meta.MaxKind = fallbackKind; meta.FlagNote = fallbackNote; meta.Tag = " " + FormatSubModTag(fallbackKind, fallbackNote); meta.DisplayName = "Workshop #" + idStr + meta.Tag; }
                    else meta.DisplayName = "Workshop #" + idStr;
                    return meta;
                }
                if (SegmentIsReparsePoint(modsDir))
                { meta.MaxKind = ModRiskKind.WarnReparsePoint; meta.Tag = " " + FormatSubModTag(meta.MaxKind); meta.DisplayName = "Workshop #" + idStr + meta.Tag; return meta; }
                ModRiskKind strayKind = ModRiskKind.None;
                string strayNote = null;
                List<SubModInfo> subMods = new List<SubModInfo>();
                try
                {
                    string[] subDirs = Directory.GetDirectories(modsDir);
                    for (int i = 0; i < subDirs.Length; i++)
                    {
                        SubModInfo sm = InspectSubModFolder(subDirs[i], wid);
                        if (sm != null && !string.IsNullOrEmpty(sm.Name)) subMods.Add(sm);
                    }
                }
                catch (Exception) { strayKind = ModRiskKind.WarnUnreadablePath; }
                string itemStrayNote;
                ModRiskKind itemStray = InspectStrayBinaries(itemDir, "mods", wid, out itemStrayNote);
                if (itemStray > strayKind) { strayKind = itemStray; strayNote = itemStrayNote; }

                if (subMods.Count == 0)
                {
                    string fallbackNote;
                    ModRiskKind fallbackKind = InspectStrayBinaries(modsDir, null, wid, out fallbackNote);
                    if (strayKind > fallbackKind) { fallbackKind = strayKind; fallbackNote = strayNote; }
                    if (fallbackKind != ModRiskKind.None)
                    {
                        meta.MaxKind = fallbackKind;
                        meta.FlagNote = fallbackNote;
                        meta.Tag = " " + FormatSubModTag(fallbackKind, fallbackNote);
                        meta.DisplayName = "Workshop #" + idStr + meta.Tag;
                    }
                    else
                    {
                        meta.DisplayName = "Workshop #" + idStr;
                    }
                    return meta;
                }

                if (strayKind != ModRiskKind.WarnReparsePoint)
                {
                    string looseNote;
                    ModRiskKind looseInMods = InspectLooseFilesInDirectory(modsDir, wid, out looseNote);
                    if (looseInMods > strayKind) { strayKind = looseInMods; strayNote = looseNote; }
                }

                if (subMods.Count == 1)
                {
                    SubModInfo only = subMods[0];
                    bool useStray = strayKind > only.Kind;
                    ModRiskKind effectiveKind = useStray ? strayKind : only.Kind;
                    string effectiveNote = useStray ? strayNote : only.FlagNote;
                    meta.MaxKind = effectiveKind;
                    meta.FlagNote = effectiveNote;
                    meta.LoaderSig = only.LoaderSig;
                    meta.Tag = " " + FormatSubModTag(effectiveKind, effectiveNote);
                    meta.DisplayName = only.Name + meta.Tag;
                    return meta;
                }

                if (strayKind >= ModRiskKind.WarnRequiresFjlNoJar)
                {
                    SubModInfo stray = new SubModInfo();
                    stray.Name = "(Workshop root / outside sub-mods)";
                    stray.Kind = strayKind;
                    stray.FlagNote = strayNote;
                    subMods.Add(stray);
                }

                // Multi-submod pack: place Lua/base mods first, then alphabetical
                subMods.Sort(delegate(SubModInfo a, SubModInfo b)
                {
                    int ga = a.Kind == ModRiskKind.None ? 0 : 1;
                    int gb = b.Kind == ModRiskKind.None ? 0 : 1;
                    if (ga != gb) return ga.CompareTo(gb);
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });

                bool hasLua = false;
                bool hasJava = false;
                bool hasFjl = false;
                bool hasZb = false;
                ModRiskKind maxWarn = ModRiskKind.None;
                string maxWarnNote = null;
                int warnCount = 0;

                for (int i = 0; i < subMods.Count; i++)
                {
                    ModRiskKind k = subMods[i].Kind;
                    if (k > meta.MaxKind) { meta.MaxKind = k; meta.FlagNote = subMods[i].FlagNote; }

                    if (k == ModRiskKind.None)
                    {
                        hasLua = true;
                    }
                    else if (k >= ModRiskKind.WarnRequiresFjlNoJar)
                    {
                        hasJava = true;
                        if (k > maxWarn) { maxWarn = k; maxWarnNote = subMods[i].FlagNote; }
                        warnCount++;
                    }
                    else
                    {
                        hasJava = true;
                        if (k == ModRiskKind.JavaZombieBuddy) hasZb = true;
                        if (k == ModRiskKind.JavaFjl) hasFjl = true;
                    }
                }

                string packTag = " [LUA]";
                if (warnCount > 0)
                {
                    packTag = (warnCount == 1 && !hasLua)
                        ? (" " + FormatSubModTag(maxWarn, maxWarnNote))
                        : (warnCount == 1 ? " [CHECK: 1 sub-mod to review]" : (" [CHECK: " + warnCount + " sub-mods to review]"));
                }
                else if (hasLua && hasJava)
                {
                    if (hasZb) packTag = " [LUA + JAVA/ZB]";
                    else if (hasFjl) packTag = " [LUA + JAVA/FJL]";
                    else packTag = " [LUA + JAVA]";
                }
                else if (hasJava)
                {
                    if (hasZb) packTag = " [JAVA / ZombieBuddy]";
                    else if (hasFjl) packTag = " [JAVA / FJL]";
                    else packTag = " [JAVA]";
                }
                meta.Tag = packTag;
                meta.SubMods = subMods;
                List<string> sigParts = null;
                for (int i = 0; i < subMods.Count; i++)
                {
                    if (!string.IsNullOrEmpty(subMods[i].LoaderSig))
                    {
                        if (sigParts == null) sigParts = new List<string>();
                        sigParts.Add(subMods[i].LoaderSig);
                    }
                }
                if (sigParts != null)
                {
                    sigParts.Sort(StringComparer.Ordinal);
                    meta.LoaderSig = string.Join("||", sigParts.ToArray());
                }
                string packName = InferPackName(subMods);
                if (packName != null)
                {
                    meta.DisplayName = packName + packTag;
                }
                else
                {
                    int extra = subMods.Count - 1;
                    string suffix = extra == 1 ? " (+1 sub-mod)" : " (+" + extra + " sub-mods)";
                    meta.DisplayName = subMods[0].Name + suffix + packTag;
                }
                return meta;
            }

            private static readonly string[] GenericPackPrefixes = new string[]
            {
                "the", "a", "an", "my", "pz", "mod", "mods", "pack", "build",
                "b41", "b42", "42", "project", "project zomboid", "zomboid",
                "new", "improved", "better", "simple", "advanced", "extended",
                "custom", "reworked", "true", "vanilla", "realistic", "more",
                "extra", "all", "no", "auto", "quick", "mini", "ultimate", "super",
                "vehicle", "vehicles", "car", "cars", "weapon", "weapons", "gun", "guns",
                "item", "items", "map", "maps", "tile", "tiles", "sound", "sounds",
                "music", "clothing", "clothes", "armor", "gear", "food", "craft",
                "crafting", "building", "trait", "traits", "skill", "skills",
                "zombie", "zombies", "npc", "npcs", "patch", "fix", "addon", "common",
                "lite", "full", "main", "core", "base", "ui"
            };

            private static bool IsPackSep(char c)
            {
                return char.IsWhiteSpace(c) ||
                       c == '-' || c == '\u2013' || c == '\u2014' ||
                       c == ':' || c == ';' || c == ',' || c == '.' ||
                       c == '+' || c == '/' || c == '\\' || c == '|' ||
                       c == '(' || c == ')' || c == '[' || c == ']' ||
                       c == '{' || c == '}' || c == '&' || c == '_';
            }

            private static bool IsTrailingPackJunk(char c)
            {
                return char.IsWhiteSpace(c) ||
                       c == '-' || c == '\u2013' || c == '\u2014' ||
                       c == ':' || c == ';' || c == ',' || c == '.' ||
                       c == '+' || c == '/' || c == '\\' || c == '|' ||
                       c == '(' || c == '[' || c == '{' || c == '&' || c == '_';
            }

            private static int CountChar(string s, char ch)
            {
                int count = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    if (s[i] == ch) count++;
                }
                return count;
            }

            private static bool IsGenericPrefix(string s)
            {
                for (int i = 0; i < GenericPackPrefixes.Length; i++)
                {
                    if (string.Equals(s, GenericPackPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }

            private static string InferPackName(List<SubModInfo> subMods)
            {
                if (subMods == null || subMods.Count < 2) return null;

                // Pick shortest name as base candidate for cleaner casing
                string baseName = subMods[0].Name;
                for (int i = 1; i < subMods.Count; i++)
                {
                    if (subMods[i].Name.Length < baseName.Length)
                    {
                        baseName = subMods[i].Name;
                    }
                }

                int prefixLen = baseName.Length;
                for (int i = 0; i < subMods.Count; i++)
                {
                    string n = subMods[i].Name;
                    int limit = Math.Min(prefixLen, n.Length);
                    int j = 0;
                    while (j < limit && char.ToLowerInvariant(baseName[j]) == char.ToLowerInvariant(n[j]))
                    {
                        j++;
                    }
                    prefixLen = j;
                    if (prefixLen == 0) return null;
                }

                // Backtrack to a clean word/delimiter boundary across all sub-mods
                while (prefixLen > 0)
                {
                    bool clean = true;
                    for (int i = 0; i < subMods.Count; i++)
                    {
                        string n = subMods[i].Name;
                        if (prefixLen < n.Length &&
                            !IsPackSep(n[prefixLen]) &&
                            !IsPackSep(n[prefixLen - 1]))
                        {
                            clean = false;
                            break;
                        }
                    }
                    if (clean) break;
                    prefixLen--;
                }

                string cand = baseName.Substring(0, prefixLen);

                // Trim dangling punctuation and unclosed '(' or '[' (e.g. "Foo (v1.0)" + "Foo (v1.2)" -> "Foo")
                while (true)
                {
                    int end = cand.Length;
                    while (end > 0 && IsTrailingPackJunk(cand[end - 1])) end--;
                    if (end != cand.Length) cand = cand.Substring(0, end);

                    if (CountChar(cand, '(') > CountChar(cand, ')'))
                    {
                        int idx = cand.LastIndexOf('(');
                        cand = idx >= 0 ? cand.Substring(0, idx) : string.Empty;
                        continue;
                    }
                    if (CountChar(cand, '[') > CountChar(cand, ']'))
                    {
                        int idx = cand.LastIndexOf('[');
                        cand = idx >= 0 ? cand.Substring(0, idx) : string.Empty;
                        continue;
                    }
                    break;
                }

                if (cand.Length == 0) return null;

                // Reject pure leading tags like "[B42]" or "(B42)"
                if ((cand[0] == '[' && cand[cand.Length - 1] == ']' && cand.IndexOf(']') == cand.Length - 1) ||
                    (cand[0] == '(' && cand[cand.Length - 1] == ')' && cand.IndexOf(')') == cand.Length - 1))
                {
                    return null;
                }

                int alnum = 0;
                for (int i = 0; i < cand.Length; i++)
                {
                    if (char.IsLetterOrDigit(cand[i])) alnum++;
                }
                if (alnum < 3) return null;

                bool exactMatch = false;
                for (int i = 0; i < subMods.Count; i++)
                {
                    if (string.Equals(subMods[i].Name, cand, StringComparison.OrdinalIgnoreCase))
                    {
                        exactMatch = true;
                        break;
                    }
                }
                if (!exactMatch && IsGenericPrefix(cand)) return null;

                if (!exactMatch && cand.IndexOf(' ') < 0 && cand.IndexOf('\t') < 0)
                {
                    for (int i = 0; i < subMods.Count; i++)
                    {
                        string n = subMods[i].Name;
                        int k = cand.Length;
                        while (k < n.Length && char.IsWhiteSpace(n[k])) k++;
                        if (k < n.Length)
                        {
                            char next = n[k];
                            bool isExplicitDelim =
                                next == '-' || next == '\u2013' || next == '\u2014' ||
                                next == ':' || next == '(' || next == '[' ||
                                next == '{' || next == '/' || next == '|';
                            if (!isExplicitDelim) return null;
                        }
                    }
                }

                return cand;
            }

            private static void MergeCommonModInfo(ParsedModInfo target, ParsedModInfo common)
            {
                if (string.IsNullOrEmpty(target.Name) && !string.IsNullOrEmpty(common.Name)) target.Name = common.Name;
                if (string.IsNullOrEmpty(target.Id) && !string.IsNullOrEmpty(common.Id)) target.Id = common.Id;
                if (common.IsZombieBuddyId) target.IsZombieBuddyId = true;
                if (common.RequiresZombieBuddy) target.RequiresZombieBuddy = true;
                if (common.RequiresFjl) target.RequiresFjl = true;
                if (common.HasJavaKeys) target.HasJavaKeys = true;
                if (common.JavaJarFiles != null && common.JavaJarFiles.Count > 0)
                {
                    if (target.JavaJarFiles == null) target.JavaJarFiles = new List<string>();
                    target.JavaJarFiles.AddRange(common.JavaJarFiles);
                }
                if (common.JavaPkgNames != null && common.JavaPkgNames.Count > 0)
                {
                    if (target.JavaPkgNames == null) target.JavaPkgNames = new List<string>();
                    target.JavaPkgNames.AddRange(common.JavaPkgNames);
                }
                if (common.JavaPreloads != null && common.JavaPreloads.Count > 0)
                {
                    if (target.JavaPreloads == null) target.JavaPreloads = new List<string>();
                    target.JavaPreloads.AddRange(common.JavaPreloads);
                }
            }

            private static void AppendNormalizedSigItems(List<string> dst, string prefix, List<string> src)
            {
                if (src == null) return;
                for (int i = 0; i < src.Count; i++)
                {
                    string v = (src[i] ?? string.Empty).Trim().Replace('/', '\\').ToLowerInvariant();
                    if (v.Length > 0) dst.Add(prefix + v);
                }
            }

            private static string BuildLoaderSig(ParsedModInfo info)
            {
                if (info == null) return null;
                List<string> parts = new List<string>();
                if (info.IsZombieBuddyId) parts.Add("id:zb");
                if (info.RequiresZombieBuddy) parts.Add("req:zb");
                if (info.RequiresFjl) parts.Add("req:fjl");
                AppendNormalizedSigItems(parts, "jar:", info.JavaJarFiles);
                AppendNormalizedSigItems(parts, "pkg:", info.JavaPkgNames);
                AppendNormalizedSigItems(parts, "pre:", info.JavaPreloads);
                if (parts.Count == 0) return null;
                parts.Sort(StringComparer.Ordinal);
                StringBuilder sb = new StringBuilder();
                string prev = null;
                for (int i = 0; i < parts.Count; i++)
                {
                    if (prev != null && string.Equals(prev, parts[i], StringComparison.Ordinal)) continue;
                    if (sb.Length > 0) sb.Append('|');
                    sb.Append(parts[i]);
                    prev = parts[i];
                }
                return sb.ToString();
            }

            private sealed class ModInfoEntry { public string Dir; public ParsedModInfo Info; public int Minor; public int Patch; }

            private static SubModInfo InspectSubModFolder(string modFolder, ulong wid)
            {
                if (SegmentIsReparsePoint(modFolder))
                {
                    string fn = SanitizeDisplayText(Path.GetFileName(modFolder), 127);
                    SubModInfo rp = new SubModInfo(); rp.Name = string.IsNullOrEmpty(fn) ? "(unnamed sub-mod)" : fn; rp.Kind = ModRiskKind.WarnReparsePoint; return rp;
                }
                List<ModInfoEntry> entries = new List<ModInfoEntry>();
                bool dirErr = false; string bestVersionDir = null; int bestMinor = -2, bestPatch = -1;
                try
                {
                    string[] dirs = Directory.GetDirectories(modFolder);
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        int minor, patch;
                        if (TryParseB42VersionDir(Path.GetFileName(dirs[i]), out minor, out patch))
                        {
                            if (SegmentIsReparsePoint(dirs[i]))
                            {
                                string rfn = SanitizeDisplayText(Path.GetFileName(modFolder), 127);
                                SubModInfo vrp = new SubModInfo(); vrp.Name = string.IsNullOrEmpty(rfn) ? "(unnamed sub-mod)" : rfn; vrp.Kind = ModRiskKind.WarnReparsePoint; return vrp;
                            }
                            string cand = Path.Combine(dirs[i], "mod.info");
                            if (File.Exists(cand))
                            {
                                bool miErr;
                                ParsedModInfo pi = ReadModInfo(cand, out miErr);
                                if (miErr) dirErr = true;
                                if (pi != null) { ModInfoEntry e = new ModInfoEntry(); e.Dir = dirs[i]; e.Info = pi; e.Minor = minor; e.Patch = patch; entries.Add(e); }
                                if (minor > bestMinor || (minor == bestMinor && patch > bestPatch)) { bestMinor = minor; bestPatch = patch; bestVersionDir = dirs[i]; }
                            }
                        }
                    }
                }
                catch (Exception) { dirErr = true; }
                string commonDir = Path.Combine(modFolder, "common"), commonInfo = Path.Combine(commonDir, "mod.info");
                if (Directory.Exists(commonDir) && SegmentIsReparsePoint(commonDir))
                {
                    string cfn = SanitizeDisplayText(Path.GetFileName(modFolder), 127);
                    SubModInfo crp = new SubModInfo(); crp.Name = string.IsNullOrEmpty(cfn) ? "(unnamed sub-mod)" : cfn; crp.Kind = ModRiskKind.WarnReparsePoint; return crp;
                }
                if (File.Exists(commonInfo)) { bool miErr; ParsedModInfo cp = ReadModInfo(commonInfo, out miErr); if (miErr) dirErr = true; if (cp != null) { ModInfoEntry e = new ModInfoEntry(); e.Dir = commonDir; e.Info = cp; e.Minor = -3; entries.Add(e); } }
                string rootInfo = Path.Combine(modFolder, "mod.info");
                if (File.Exists(rootInfo)) { bool miErr; ParsedModInfo rp = ReadModInfo(rootInfo, out miErr); if (miErr) dirErr = true; if (rp != null) { ModInfoEntry e = new ModInfoEntry(); e.Dir = modFolder; e.Info = rp; e.Minor = -4; entries.Add(e); } }
                entries.Sort(delegate(ModInfoEntry a, ModInfoEntry b) { int c = b.Minor.CompareTo(a.Minor); return c != 0 ? c : b.Patch.CompareTo(a.Patch); });

                ParsedModInfo merged = null; bool hasSuspiciousJar = false, hasDeclaredJar = false;
                for (int i = 0; i < entries.Count; i++)
                {
                    ModInfoEntry e = entries[i];
                    if (merged == null) merged = new ParsedModInfo();
                    MergeCommonModInfo(merged, e.Info);
                    if (e.Info.ModInfoOversized) merged.ModInfoOversized = true;
                    if (e.Info.JavaJarFiles != null)
                    {
                        for (int j = 0; j < e.Info.JavaJarFiles.Count; j++)
                        {
                            string jp = e.Info.JavaJarFiles[j]; if (string.IsNullOrEmpty(jp)) continue;
                            if (IsSuspiciousRelativeJarPath(jp, e.Dir, modFolder)) hasSuspiciousJar = true;
                            else if (!hasDeclaredJar && DeclaredJarExists(jp, e.Dir, modFolder, bestVersionDir)) hasDeclaredJar = true;
                        }
                    }
                }
                if (merged != null && string.IsNullOrEmpty(merged.Name) && !string.IsNullOrEmpty(merged.Id)) merged.Name = merged.Id;
                if (merged == null)
                {
                    string fbNote = null;
                    ModRiskKind fb = dirErr ? ModRiskKind.WarnUnreadablePath : InspectStrayBinaries(modFolder, null, wid, out fbNote);
                    if (fb == ModRiskKind.None) return null;
                    string fn = SanitizeDisplayText(Path.GetFileName(modFolder), 127);
                    SubModInfo ws = new SubModInfo(); ws.Name = string.IsNullOrEmpty(fn) ? "(unnamed sub-mod)" : fn; ws.Kind = fb; ws.FlagNote = fbNote; return ws;
                }
                if (string.IsNullOrEmpty(merged.Name)) { string fn = SanitizeDisplayText(Path.GetFileName(modFolder), 127); merged.Name = string.IsNullOrEmpty(fn) ? "(unnamed sub-mod)" : fn; }
                SubModInfo sm = new SubModInfo(); sm.Name = merged.Name;
                string flagNote;
                sm.Kind = ClassifyModRisk(merged, modFolder, hasSuspiciousJar, hasDeclaredJar, dirErr, wid, out flagNote);
                sm.FlagNote = flagNote;
                sm.LoaderSig = BuildLoaderSig(merged);
                return sm;
            }

            private static ModRiskKind ClassifyModRisk(ParsedModInfo info, string modFolder, bool hasSuspiciousJar, bool hasDeclaredJarFile, bool priorDirErr, ulong wid, out string flagNote)
            {
                flagNote = null;
                if (hasSuspiciousJar) return ModRiskKind.WarnSuspiciousJarPath;
                if (info.ModInfoOversized) return ModRiskKind.WarnModInfoTooLarge;
                bool hasJavaBin, hasNativeBin, hasReparsePoint, scanTruncated, hitDirCap, scanError;
                ScanFolderBinaries(modFolder, null, out hasJavaBin, out hasNativeBin, out hasReparsePoint, out scanTruncated, out hitDirCap, out scanError, out flagNote);
                bool hasLocalBinaries = hasJavaBin || hasNativeBin;
                if (hasReparsePoint) { flagNote = null; return ModRiskKind.WarnReparsePoint; }
                if (scanError || priorDirErr) { flagNote = null; return ModRiskKind.WarnUnreadablePath; }
                if (info.IsZombieBuddyId && wid == OfficialZombieBuddyWorkshopId) { flagNote = null; return ModRiskKind.JavaFramework; }
                if (hasNativeBin) return ModRiskKind.WarnNativeBinary;
                bool isDeclaredJava = info.HasJavaKeys || info.RequiresZombieBuddy || info.RequiresFjl;
                if (hasJavaBin && !isDeclaredJava)
                {
                    flagNote = scanTruncated ? "[CHECK: Contains unlisted .jar/.class file, partial scan]" : null;
                    return ModRiskKind.WarnUndeclaredBinary;
                }
                if (scanTruncated)
                {
                    flagNote = hitDirCap ? "[CHECK: Partial scan - over 16,384 folders]" : "[CHECK: Partial scan - nested >24 deep]";
                    return ModRiskKind.WarnScanLimitReached;
                }
                flagNote = null;
                if (info.HasJavaKeys || (info.RequiresZombieBuddy && (hasLocalBinaries || hasDeclaredJarFile))) return ModRiskKind.JavaZombieBuddy;
                if (info.RequiresZombieBuddy) return ModRiskKind.WarnRequiresZbNoJar;
                if (info.RequiresFjl) return hasLocalBinaries ? ModRiskKind.JavaFjl : ModRiskKind.WarnRequiresFjlNoJar;
                return ModRiskKind.None;
            }

            private static bool SegmentIsReparsePoint(string path)
            {
                try
                {
                    FileAttributes attrs = File.GetAttributes(path);
                    return (attrs & FileAttributes.ReparsePoint) != 0;
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch (Exception) { return true; }
            }

            private static bool HasReparsePointWithinRoot(string fullRootWithSlash, string fullTarget)
            {
                string rootTrim = fullRootWithSlash.TrimEnd('\\');
                if (SegmentIsReparsePoint(rootTrim)) return true;

                if (fullTarget.Length <= fullRootWithSlash.Length) return false;
                string rel = fullTarget.Substring(fullRootWithSlash.Length).TrimEnd('\\');
                if (rel.Length == 0) return false;

                string[] parts = rel.Split('\\');
                string cur = rootTrim;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length == 0) continue;
                    cur = Path.Combine(cur, parts[i]);
                    if (SegmentIsReparsePoint(cur)) return true;
                }
                return false;
            }

            private static bool IsSuspiciousRelativeJarPath(string rawPath, string infoDir, string modFolder)
            {
                string p = rawPath.Trim();
                if (p.Length == 0) return false;
                string normalized = p.Replace('/', '\\');
                if (Path.IsPathRooted(normalized)) return true;
                if (normalized.IndexOf(':') >= 0) return true;

                try
                {
                    string baseDir = !string.IsNullOrEmpty(infoDir) ? infoDir : modFolder;
                    string fullRoot = Path.GetFullPath(modFolder);
                    if (!fullRoot.EndsWith("\\", StringComparison.Ordinal)) fullRoot += "\\";

                    string fullBase = Path.GetFullPath(baseDir);
                    string fullBaseCheck = fullBase.EndsWith("\\", StringComparison.Ordinal) ? fullBase : (fullBase + "\\");
                    if (!fullBaseCheck.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) return true;
                    if (HasReparsePointWithinRoot(fullRoot, fullBase)) return true;

                    string fullJar = Path.GetFullPath(Path.Combine(fullBase, normalized));
                    if (!fullJar.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) return true;
                    if (HasReparsePointWithinRoot(fullRoot, fullJar)) return true;
                }
                catch (Exception)
                {
                    return true;
                }
                return false;
            }

            private static bool DeclaredJarExists(string relJarPath, string infoDir, string modFolder, string versionDir)
            {
                try
                {
                    string norm = relJarPath.Trim().Replace('/', '\\').TrimStart('\\');
                    if (norm.Length == 0) return false;

                    if (!string.IsNullOrEmpty(infoDir) && File.Exists(Path.Combine(infoDir, norm)))
                    {
                        return true;
                    }
                    if (!string.IsNullOrEmpty(versionDir) && File.Exists(Path.Combine(versionDir, norm)))
                    {
                        return true;
                    }
                    string commonDir = Path.Combine(modFolder, "common");
                    if (Directory.Exists(commonDir) && File.Exists(Path.Combine(commonDir, norm)))
                    {
                        return true;
                    }
                    if (File.Exists(Path.Combine(modFolder, norm)))
                    {
                        return true;
                    }
                }
                catch (Exception) { }
                return false;
            }

            private static bool ExtEqualsAscii(string s, int start, int len, string litLower)
            {
                if (len != litLower.Length) return false;
                for (int i = 0; i < len; i++)
                {
                    char c = s[start + i];
                    if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                    if (c != litLower[i]) return false;
                }
                return true;
            }

            // Returns: 0 = ignored, 1 = program/library, 2 = script, 3 = java (.jar/.class)
            private static int ClassifyFileExtension(string name, out string matchedLowerExt)
            {
                matchedLowerExt = null;
                if (string.IsNullOrEmpty(name)) return 0;
                int dot = name.LastIndexOf('.');
                if (dot < 0) return 0;
                int start = dot + 1;
                int len = name.Length - start;
                if (len < 2 || len > 5) return 0;

                char c0 = name[start];
                if (c0 >= 'A' && c0 <= 'Z') c0 = (char)(c0 + 32);

                switch (c0)
                {
                    case 'b':
                        if (ExtEqualsAscii(name, start, len, "bat")) { matchedLowerExt = ".bat"; return 2; }
                        return 0;
                    case 'c':
                        if (ExtEqualsAscii(name, start, len, "class")) { matchedLowerExt = ".class"; return 3; }
                        if (ExtEqualsAscii(name, start, len, "cmd")) { matchedLowerExt = ".cmd"; return 2; }
                        if (ExtEqualsAscii(name, start, len, "com")) { matchedLowerExt = ".com"; return 1; }
                        return 0;
                    case 'd':
                        if (ExtEqualsAscii(name, start, len, "dll")) { matchedLowerExt = ".dll"; return 1; }
                        if (ExtEqualsAscii(name, start, len, "dylib")) { matchedLowerExt = ".dylib"; return 1; }
                        if (ExtEqualsAscii(name, start, len, "drv")) { matchedLowerExt = ".drv"; return 1; }
                        return 0;
                    case 'e':
                        if (ExtEqualsAscii(name, start, len, "exe")) { matchedLowerExt = ".exe"; return 1; }
                        return 0;
                    case 'h':
                        if (ExtEqualsAscii(name, start, len, "hta")) { matchedLowerExt = ".hta"; return 2; }
                        return 0;
                    case 'j':
                        if (ExtEqualsAscii(name, start, len, "jar")) { matchedLowerExt = ".jar"; return 3; }
                        if (ExtEqualsAscii(name, start, len, "js")) { matchedLowerExt = ".js"; return 2; }
                        if (ExtEqualsAscii(name, start, len, "jse")) { matchedLowerExt = ".jse"; return 2; }
                        return 0;
                    case 'm':
                        if (ExtEqualsAscii(name, start, len, "msi")) { matchedLowerExt = ".msi"; return 1; }
                        return 0;
                    case 'p':
                        if (ExtEqualsAscii(name, start, len, "ps1")) { matchedLowerExt = ".ps1"; return 2; }
                        if (ExtEqualsAscii(name, start, len, "psm1")) { matchedLowerExt = ".psm1"; return 2; }
                        if (ExtEqualsAscii(name, start, len, "pif")) { matchedLowerExt = ".pif"; return 1; }
                        return 0;
                    case 's':
                        if (ExtEqualsAscii(name, start, len, "so")) { matchedLowerExt = ".so"; return 1; }
                        if (ExtEqualsAscii(name, start, len, "sys")) { matchedLowerExt = ".sys"; return 1; }
                        if (ExtEqualsAscii(name, start, len, "scr")) { matchedLowerExt = ".scr"; return 1; }
                        return 0;
                    case 'v':
                        if (ExtEqualsAscii(name, start, len, "vbs")) { matchedLowerExt = ".vbs"; return 2; }
                        if (ExtEqualsAscii(name, start, len, "vbe")) { matchedLowerExt = ".vbe"; return 2; }
                        return 0;
                    case 'w':
                        if (ExtEqualsAscii(name, start, len, "wsf")) { matchedLowerExt = ".wsf"; return 2; }
                        return 0;
                    default:
                        return 0;
                }
            }

            private static void AddFlagExt(ref List<string> exts, string lowerExt)
            {
                if (string.IsNullOrEmpty(lowerExt)) return;
                if (exts == null) exts = new List<string>(3);
                if (exts.Count >= 3) return;
                for (int i = 0; i < exts.Count; i++)
                {
                    if (string.Equals(exts[i], lowerExt, StringComparison.Ordinal)) return;
                }
                exts.Add(lowerExt);
            }

            private static string BuildNativeFlagNote(bool hasProgramBin, bool hasScriptFile, List<string> progExts, List<string> scriptExts, bool partialScan)
            {
                if (!hasProgramBin && !hasScriptFile) return null;
                List<string> chosen = hasProgramBin ? progExts : scriptExts;
                string extList = (chosen != null && chosen.Count > 0) ? (" (" + string.Join(", ", chosen.ToArray()) + ")") : string.Empty;
                string tail = partialScan ? ", partial scan]" : "]";
                if (hasProgramBin) return "[CHECK: Includes program/library file" + extList + tail;
                return "[CHECK: Includes script file" + extList + tail;
            }

            private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10u;
            private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400u;
            private const int FindExInfoBasic = 1;
            private const int FindExSearchNameMatch = 0;
            private const uint FIND_FIRST_EX_LARGE_FETCH = 2u;
            private const int ERROR_FILE_NOT_FOUND = 2;
            private const int ERROR_PATH_NOT_FOUND = 3;
            private const int ERROR_NO_MORE_FILES = 18;
            private const int ERROR_INVALID_PARAMETER = 87;
            private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct WIN32_FIND_DATAW
            {
                public uint dwFileAttributes;
                public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
                public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
                public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
                public uint nFileSizeHigh;
                public uint nFileSizeLow;
                public uint dwReserved0;
                public uint dwReserved1;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                public string cFileName;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
                public string cAlternateFileName;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData, int fSearchOp, IntPtr lpSearchFilter, uint dwAdditionalFlags);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

            private static IntPtr OpenFindHandle(string pattern, out WIN32_FIND_DATAW data, out int error)
            {
                error = 0;
                IntPtr h = FindFirstFileExW(pattern, FindExInfoBasic, out data, FindExSearchNameMatch, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
                if (h == INVALID_HANDLE_VALUE)
                {
                    error = Marshal.GetLastWin32Error();
                    if (error == ERROR_INVALID_PARAMETER)
                    {
                        h = FindFirstFileW(pattern, out data);
                        error = (h == INVALID_HANDLE_VALUE) ? Marshal.GetLastWin32Error() : 0;
                    }
                }
                return h;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool FindClose(IntPtr hFindFile);

            private static ModRiskKind InspectLooseFilesInDirectory(string dir, ulong wid, out string flagNote)
            {
                flagNote = null;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return ModRiskKind.None;
                if (SegmentIsReparsePoint(dir)) return ModRiskKind.WarnReparsePoint;
                bool hasJava = false, hasProgram = false, hasScript = false, err = false;
                List<string> progExts = null, scriptExts = null;
                string pattern = dir.EndsWith("\\", StringComparison.Ordinal) ? (dir + "*") : (dir + "\\*");
                WIN32_FIND_DATAW data;
                int openErr;
                IntPtr hFind = OpenFindHandle(pattern, out data, out openErr);
                if (hFind == INVALID_HANDLE_VALUE)
                {
                    if (openErr != ERROR_FILE_NOT_FOUND && openErr != ERROR_PATH_NOT_FOUND && openErr != ERROR_NO_MORE_FILES) err = true;
                }
                else
                {
                    try
                    {
                        do
                        {
                            string name = data.cFileName;
                            if (string.IsNullOrEmpty(name) || name == "." || name == "..") continue;
                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) continue;
                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return ModRiskKind.WarnReparsePoint;
                            string ext;
                            int cls = ClassifyFileExtension(name, out ext);
                            if (cls == 1) { hasProgram = true; AddFlagExt(ref progExts, ext); }
                            else if (cls == 2) { hasScript = true; AddFlagExt(ref scriptExts, ext); }
                            else if (cls == 3) hasJava = true;
                        }
                        while (FindNextFileW(hFind, out data));
                        int nextErr = Marshal.GetLastWin32Error();
                        if (nextErr != ERROR_NO_MORE_FILES) err = true;
                    }
                    finally { FindClose(hFind); }
                }
                if (err) return ModRiskKind.WarnUnreadablePath;
                if ((hasProgram || hasScript) && wid != OfficialZombieBuddyWorkshopId)
                {
                    flagNote = BuildNativeFlagNote(hasProgram, hasScript, progExts, scriptExts, false);
                    return ModRiskKind.WarnNativeBinary;
                }
                if (hasJava) return wid == OfficialZombieBuddyWorkshopId ? ModRiskKind.None : ModRiskKind.WarnUndeclaredBinary;
                return ModRiskKind.None;
            }

            private static ModRiskKind InspectStrayBinaries(string rootFolder, string skipTopChildName, ulong wid, out string flagNote)
            {
                bool hasJavaBin, hasNativeBin, hasReparsePoint, scanTruncated, hitDirCap, scanError;
                ScanFolderBinaries(rootFolder, skipTopChildName, out hasJavaBin, out hasNativeBin, out hasReparsePoint, out scanTruncated, out hitDirCap, out scanError, out flagNote);
                if (hasReparsePoint) { flagNote = null; return ModRiskKind.WarnReparsePoint; }
                if (scanError) { flagNote = null; return ModRiskKind.WarnUnreadablePath; }
                if (hasNativeBin && wid != OfficialZombieBuddyWorkshopId) return ModRiskKind.WarnNativeBinary;
                if (hasJavaBin && wid != OfficialZombieBuddyWorkshopId)
                {
                    flagNote = scanTruncated ? "[CHECK: Contains unlisted .jar/.class file, partial scan]" : null;
                    return ModRiskKind.WarnUndeclaredBinary;
                }
                if (scanTruncated)
                {
                    flagNote = hitDirCap ? "[CHECK: Partial scan - over 16,384 folders]" : "[CHECK: Partial scan - nested >24 deep]";
                    return ModRiskKind.WarnScanLimitReached;
                }
                flagNote = null;
                return ModRiskKind.None;
            }

            private static void ScanFolderBinaries(string rootFolder, string skipTopChildName,
                                                   out bool hasJavaBin, out bool hasNativeBin,
                                                   out bool hasReparsePoint, out bool scanTruncated,
                                                   out bool hitDirCap, out bool scanError, out string flagNote)
            {
                const int maxDirs = 16384, maxDepth = 24;
                hasJavaBin = false; hasNativeBin = false; hasReparsePoint = false;
                scanTruncated = false; hitDirCap = false; scanError = false; flagNote = null;
                if (string.IsNullOrEmpty(rootFolder) || !Directory.Exists(rootFolder)) return;
                if (SegmentIsReparsePoint(rootFolder)) { hasReparsePoint = true; return; }

                bool hasProgram = false, hasScript = false;
                List<string> progExts = null, scriptExts = null;
                Queue<KeyValuePair<string, int>> queue = new Queue<KeyValuePair<string, int>>();
                queue.Enqueue(new KeyValuePair<string, int>(rootFolder, 0));
                int visited = 0;

                while (queue.Count > 0)
                {
                    if (visited >= maxDirs) { scanTruncated = true; hitDirCap = true; break; }
                    KeyValuePair<string, int> item = queue.Dequeue();
                    string dir = item.Key; int depth = item.Value; visited++;
                    string pattern = dir.EndsWith("\\", StringComparison.Ordinal) ? (dir + "*") : (dir + "\\*");
                    WIN32_FIND_DATAW data;
                    int openErr;
                    IntPtr hFind = OpenFindHandle(pattern, out data, out openErr);
                    if (hFind == INVALID_HANDLE_VALUE)
                    {
                        if (openErr != ERROR_FILE_NOT_FOUND && openErr != ERROR_PATH_NOT_FOUND && openErr != ERROR_NO_MORE_FILES) scanError = true;
                        continue;
                    }
                    try
                    {
                        do
                        {
                            string name = data.cFileName;
                            if (string.IsNullOrEmpty(name) || name == "." || name == "..") continue;
                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) { hasReparsePoint = true; return; }
                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                            {
                                if (depth == 0 && !string.IsNullOrEmpty(skipTopChildName) &&
                                    string.Equals(name, skipTopChildName, StringComparison.OrdinalIgnoreCase)) continue;
                                if (depth >= maxDepth) { scanTruncated = true; continue; }
                                queue.Enqueue(new KeyValuePair<string, int>(Path.Combine(dir, name), depth + 1));
                            }
                            else
                            {
                                string ext;
                                int cls = ClassifyFileExtension(name, out ext);
                                if (cls == 1) { hasNativeBin = true; hasProgram = true; AddFlagExt(ref progExts, ext); }
                                else if (cls == 2) { hasNativeBin = true; hasScript = true; AddFlagExt(ref scriptExts, ext); }
                                else if (cls == 3) hasJavaBin = true;
                            }
                        }
                        while (FindNextFileW(hFind, out data));
                        int nextErr = Marshal.GetLastWin32Error();
                        if (nextErr != ERROR_NO_MORE_FILES) scanError = true;
                    }
                    finally { FindClose(hFind); }
                }

                if (hasNativeBin)
                {
                    flagNote = BuildNativeFlagNote(hasProgram, hasScript, progExts, scriptExts, scanTruncated);
                }
            }

            private static bool TryParseB42VersionDir(string name, out int minorOut, out int patchOut)
            {
                minorOut = 0;
                patchOut = 0;
                if (string.Equals(name, "42", StringComparison.Ordinal))
                {
                    minorOut = -1;
                    return true;
                }
                if (string.IsNullOrEmpty(name) || !name.StartsWith("42.", StringComparison.Ordinal))
                {
                    return false;
                }

                string[] parts = name.Substring(3).Split('.');
                if (parts.Length < 1 || parts.Length > 2) return false;

                if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out minorOut) || minorOut < 0) return false;
                if (parts.Length == 2)
                {
                    if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out patchOut) || patchOut < 0) return false;
                }
                return true;
            }

            private static bool IsNumberedJavaKey(string key, string prefix)
            {
                if (string.IsNullOrEmpty(key) || key.Length < prefix.Length) return false;
                if (string.Compare(key, 0, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0)
                {
                    return false;
                }
                for (int i = prefix.Length; i < key.Length; i++)
                {
                    if (key[i] < '0' || key[i] > '9') return false;
                }
                return true;
            }

            private static ParsedModInfo ReadModInfo(string modInfoPath, out bool readError)
            {
                bool oversized;
                byte[] raw = FileReaderHelper.ReadAllBytesSafe(modInfoPath, MaxModInfoBytes, out oversized, out readError);
                if (oversized) { ParsedModInfo big = new ParsedModInfo(); big.ModInfoOversized = true; return big; }
                if (raw == null || raw.Length == 0) return null;

                string text;
                int offset = 0;
                Encoding enc;
                if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                {
                    offset = 3;
                    enc = new UTF8Encoding(false, true);
                }
                else if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                {
                    offset = 2;
                    enc = Encoding.Unicode;
                }
                else if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                {
                    offset = 2;
                    enc = Encoding.BigEndianUnicode;
                }
                else
                {
                    enc = new UTF8Encoding(false, true);
                }

                try
                {
                    text = enc.GetString(raw, offset, raw.Length - offset);
                }
                catch (DecoderFallbackException)
                {
                    text = Encoding.Default.GetString(raw, offset, raw.Length - offset);
                }

                ParsedModInfo info = new ParsedModInfo();

                using (StringReader sr = new StringReader(text))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        string trimmed = line.TrimStart(' ', '\t');
                        int eq = trimmed.IndexOf('=');
                        if (eq <= 0) continue;

                        string key = trimmed.Substring(0, eq).Trim(' ', '\t');
                        string rawVal = trimmed.Substring(eq + 1);

                        if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                        {
                            string val = SanitizeDisplayText(rawVal, 127);
                            if (val.Length > 0 && string.IsNullOrEmpty(info.Name))
                            {
                                info.Name = val;
                            }
                        }
                        else if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
                        {
                            string idVal = SanitizeDisplayText(rawVal, 127);
                            if (idVal.Length > 0 && string.IsNullOrEmpty(info.Id))
                            {
                                info.Id = idVal;
                            }
                            if (string.Equals(rawVal.Trim(' ', '\t'), "ZombieBuddy", StringComparison.OrdinalIgnoreCase))
                            {
                                info.IsZombieBuddyId = true;
                            }
                        }
                        else if (string.Equals(key, "require", StringComparison.OrdinalIgnoreCase))
                        {
                            string[] deps = rawVal.Split(new char[] { ',', ';' });
                            for (int i = 0; i < deps.Length; i++)
                            {
                                string dep = deps[i].Trim(' ', '\t', '\\', '/');
                                if (string.Equals(dep, "ZombieBuddy", StringComparison.OrdinalIgnoreCase))
                                {
                                    info.RequiresZombieBuddy = true;
                                }
                                else if (string.Equals(dep, "FadedJavaLoader", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(dep, "FJL", StringComparison.OrdinalIgnoreCase))
                                {
                                    info.RequiresFjl = true;
                                }
                            }
                        }
                        else if (IsNumberedJavaKey(key, "javaJarFile"))
                        {
                            string jar = rawVal.Trim(' ', '\t');
                            if (jar.Length >= 2 && jar[0] == '"' && jar[jar.Length - 1] == '"')
                            {
                                jar = jar.Substring(1, jar.Length - 2).Trim(' ', '\t');
                            }
                            if (jar.Length > 0)
                            {
                                info.HasJavaKeys = true;
                                if (info.JavaJarFiles == null) info.JavaJarFiles = new List<string>();
                                info.JavaJarFiles.Add(jar);
                            }
                        }
                        else if (IsNumberedJavaKey(key, "javaPkgName"))
                        {
                            string pkg = rawVal.Trim(' ', '\t');
                            if (pkg.Length > 0)
                            {
                                info.HasJavaKeys = true;
                                if (info.JavaPkgNames == null) info.JavaPkgNames = new List<string>();
                                info.JavaPkgNames.Add(pkg);
                            }
                        }
                        else if (IsNumberedJavaKey(key, "javaPreload"))
                        {
                            string pre = rawVal.Trim(' ', '\t');
                            if (pre.Length > 0)
                            {
                                info.HasJavaKeys = true;
                                if (info.JavaPreloads == null) info.JavaPreloads = new List<string>();
                                info.JavaPreloads.Add(pre);
                            }
                        }
                        else if (string.Equals(key, "ZBVersionMin", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(key, "ZBVersionMax", StringComparison.OrdinalIgnoreCase))
                        {
                            if (rawVal.Trim(' ', '\t').Length > 0)
                            {
                                info.HasJavaKeys = true;
                            }
                        }
                    }
                }

                return (string.IsNullOrEmpty(info.Name) && string.IsNullOrEmpty(info.Id) && !info.RequiresZombieBuddy && !info.RequiresFjl && !info.HasJavaKeys && !info.ModInfoOversized) ? null : info;
            }
        }
    }
}