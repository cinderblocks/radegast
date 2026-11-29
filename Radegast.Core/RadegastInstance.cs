/*
 * Radegast Metaverse Client
 * Copyright(c) 2009-2014, Radegast Development Team
 * Copyright(c) 2016-2026, Sjofn, LLC
 * All rights reserved.
 *  
 * Radegast is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Lesser General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 * 
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.See the
 * GNU General Public License for more details.
 * 
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program.If not, see<https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;
using LibreMetaverse.Appearance;
using Radegast.Commands;
using Radegast.Media;
using Radegast.Core.RLV;

namespace Radegast
{
    public abstract class RadegastInstance : IRadegastInstance
    {
        public const string INCOMPLETE_NAME = "Loading...";

        /// <summary>When was Radegast started (UTC)</summary>
        public readonly DateTime StartupTimeUTC = DateTime.UtcNow;
        /// <summary>Time zone of the current world (currently hard coded to US Pacific time)</summary>
        public TimeZoneInfo WordTimeZone = null!;
        public GridClient Client { get; private set; }
        public INetCom NetCom { get; private set; }
        /// <summary>System (not grid!) user's dir</summary>
        public string UserDir { get; protected set; } = null!;
        /// <summary>Grid client's user dir for settings and logs</summary>
        public string ClientDir => !string.IsNullOrEmpty(Client?.Self?.Name) ? Path.Combine(UserDir, Client!.Self!.Name) : Environment.CurrentDirectory;
        public string InventoryCacheFileName => Path.Combine(ClientDir, "inventory.cache");
        public string GlobalLogFile { get; protected set; } = null!;
        public bool MonoRuntime { get; } = Type.GetType("Mono.Runtime") != null;
        public string AppName { get; }
        /// <summary>Global settings for the entire application </summary>
        public Settings GlobalSettings { get; protected set; } = null!;
        /// <summary>Per client settings</summary>
        public Settings ClientSettings { get; protected set; } = null!;
        private string CrashMarkerFileName => Path.Combine(UserDir, "crash_marker");
        /// <summary>
        /// Cache of the agent's current group memberships, keyed by group UUID.
        /// Populated from <c>AgentGroupDataUpdate</c> CAPS messages; the server
        /// may deliver the full membership set across multiple successive events
        /// (observed when the account holds more groups than the legacy 42/72 cap),
        /// so entries are merged rather than replaced on each update.
        /// </summary>
        public Dictionary<UUID, Group> Groups { get; private set; } = new Dictionary<UUID, Group>();
        private readonly object _groupsLock = new object();
        // Last notice/profile flags the user set, kept until a membership update echoes them.
        // Group is a struct, and a refresh that races the SetGroupAcceptNotices round-trip
        // would otherwise put the previous flags back and notices would keep opening.
        private readonly Dictionary<UUID, (bool AcceptNotices, bool ListInProfile)> _pendingNoticeSettings = new Dictionary<UUID, (bool AcceptNotices, bool ListInProfile)>();

        /// <summary>
        /// A copy of <see cref="Groups"/> that's safe to enumerate while group updates arrive
        /// on the network thread
        /// </summary>
        public List<Group> GetGroups()
        {
            lock (_groupsLock) { return Groups.Values.ToList(); }
        }

        #region Managers
        public StateManager State { get; private set; } = null!;

        /// <summary>Manages retrieving avatar names</summary>
        public NameManager Names { get; private set; } = null!;

        /// <summary>Radegast media manager for playing streams and in world sounds</summary>
        public MediaManager MediaManager { get; private set; } = null!;

        /// <summary>Radegast command manager for executing textual console commands</summary>
        public CommandsManager CommandsManager { get; private set; } = null!;

        /// <summary>Manager for RLV functionality</summary>
        public RlvManager RLV { get; private set; } = null!;

        /// <summary>Manages default params for different grids</summary>
        public GridManager GridManger { get; private set; } = null!;

        /// <summary>Current Outfit Folder (appearance) manager</summary>
        public OutfitManager COF { get; private set; } = null!;

        /// <summary>Gesture manager</summary>
        public GestureManager GestureManager { get; private set; } = null!;

        /// <summary>LSL Syntax manager</summary>
        public LslSyntax LslSyntax { get; private set; } = null!;

        #endregion Managers

        /// <summary>Allows key emulation for moving avatar around</summary>
        public RadegastMovement Movement { get; private set; } = null!;

        private InventoryClipboard? inventoryClipboard;
        /// <summary>
        /// The last item that was cut or copied in the inventory, used for pasting
        /// in a different place on the inventory, or other places like profile
        /// that allow sending copied inventory items
        /// </summary>
        public InventoryClipboard? InventoryClipboard
        {
            get => inventoryClipboard;
            set
            {
                inventoryClipboard = value;
                OnInventoryClipboardUpdated(EventArgs.Empty);
            }
        }

        public IMSessionManager IMSessions { get; private set; } = null!;
        private InitialOutfitHandler? _initialOutfitHandler;
        // Cancellation token source for COF initialization retries
        private CancellationTokenSource? _cofInitCts;

        #region Events

        #region ClientChanged event
        /// <summary>The event subscribers, null of no subscribers</summary>
        private EventHandler<ClientChangedEventArgs>? m_ClientChanged;

        ///<summary>Raises the ClientChanged Event</summary>
        /// <param name="e">A ClientChangedEventArgs object containing
        /// the old and the new client</param>
        protected virtual void OnClientChanged(ClientChangedEventArgs e)
        {
            EventHandler<ClientChangedEventArgs>? handler = m_ClientChanged;
            handler?.Invoke(this, e);
        }

        /// <summary>Thread sync lock object</summary>
        private readonly object m_ClientChangedLock = new object();

        /// <summary>Raised when the GridClient object in the main Radegast instance is changed</summary>
        public event EventHandler<ClientChangedEventArgs> ClientChanged
        {
            add { lock (m_ClientChangedLock) { m_ClientChanged += value; } }
            remove { lock (m_ClientChangedLock) { m_ClientChanged -= value; } }
        }
        #endregion ClientChanged event

        #region InventoryClipboardUpdated event
        /// <summary>The event subscribers, null of no subscribers</summary>
        private EventHandler<EventArgs>? m_InventoryClipboardUpdated;

        ///<summary>Raises the InventoryClipboardUpdated Event</summary>
        /// <param name="e">A EventArgs object containing
        /// the old and the new client</param>
        protected virtual void OnInventoryClipboardUpdated(EventArgs e)
        {
            EventHandler<EventArgs>? handler = m_InventoryClipboardUpdated;
            handler?.Invoke(this, e);
        }

        /// <summary>Thread sync lock object</summary>
        private readonly object m_InventoryClipboardUpdatedLock = new object();

        /// <summary>Raised when the GridClient object in the main Radegast instance is changed</summary>
        public event EventHandler<EventArgs> InventoryClipboardUpdated
        {
            add { lock (m_InventoryClipboardUpdatedLock) { m_InventoryClipboardUpdated += value; } }
            remove { lock (m_InventoryClipboardUpdatedLock) { m_InventoryClipboardUpdated -= value; } }
        }
        #endregion InventoryClipboardUpdated event

        #endregion Events

        protected RadegastInstance(string appName, GridClient client0, INetCom netcom0)
        {
            AppName = appName;
            Client = client0;
            NetCom = netcom0;

            var currentDomain = AppDomain.CurrentDomain;
            currentDomain.UnhandledException += ThreadExceptionHandler;
            InitializeAppData();

            // Initialize current time zone, and mark when we started
            GetWorldTimeZone();
            StartupTimeUTC = DateTime.UtcNow;

            State = new StateManager(this);
            MediaManager = new MediaManager(this);
            CommandsManager = new CommandsManager(this);

            // Built-in chat commands (status, etc.) that live in this shared assembly - the UI
            // projects (Radegast, RadegastVeles) each have their own additional commands loaded
            // separately (Legacy via PluginManager scanning its own entry assembly; Veles via
            // whatever registers its plugin-contributed commands), so this only needs to run once
            // here rather than being duplicated in each.
            foreach (var type in typeof(RadegastCommand).Assembly.GetTypes())
            {
                CommandsManager.LoadType(type);
            }

            Movement = new RadegastMovement(this);

            InitializeClient(Client);

            GridManger = new GridManager();
            GridManger.LoadGrids();
            Names = new NameManager(this);
            GestureManager = new GestureManager(Client);
            LslSyntax = new LslSyntax(Client);

            // IMSession manager
            IMSessions = new IMSessionManager(this);
            IMSessions.SessionOpened += IMSessions_SessionOpened;
            IMSessions.SessionClosed += IMSessions_SessionClosed;
            IMSessions.TypingStarted += IMSessions_TypingStarted;
            IMSessions.TypingStopped += IMSessions_TypingStopped;

            // Initialize COF and managers that depend on it asynchronously with retry logic.
            // COF must be created before RLV, and some grids may not have the appearance
            // capabilities available immediately after client construction. Try a few
            // times with exponential backoff, then fall back to periodic retries.
            // EnsureCOFInitialized(client0);
            // Defer COF initialization until after the client has connected to a simulator
            // to avoid starting the capability wait prematurely and producing first-chance
            // exceptions. COF initialization will be started from NetCom_ClientConnected.
            // EnsureCOFInitialized(client0);
        }

        private void EnsureCOFInitialized(GridClient client)
        {
            // Cancel any previous attempt
            _cofInitCts?.Cancel();
            _cofInitCts?.Dispose();
            _cofInitCts = new CancellationTokenSource();
            var token = _cofInitCts.Token;

            Task.Run(async () =>
            {
                int attempts = 0;
                const int maxAttempts = 5;
                int delayMs = 1000;

                while (!token.IsCancellationRequested)
                {
                    attempts++;
                    try
                    {
                        Logger.Info("COF initialization requested", Client);
                        await InitializeCOFAsync(client, token).ConfigureAwait(false);
                        Logger.Info("COF initialization completed", Client);
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"COF initialization attempt {attempts} failed", ex, Client);

                        if (attempts >= maxAttempts)
                        {
                            Logger.Warn("COF initialization: maximum attempts reached, switching to periodic retry", Client);

                            // Periodic retry every 30 seconds until success or cancelled
                            while (!token.IsCancellationRequested)
                            {
                                try
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) { break; }

                                try
                                {
                                    await InitializeCOFAsync(client, token).ConfigureAwait(false);
                                    Logger.Info("COF periodic retry succeeded", Client);
                                    return;
                                }
                                catch (Exception exRetry)
                                {
                                    Logger.Warn("COF periodic retry failed", exRetry, Client);
                                }
                            }

                            break;
                        }

                        try
                        {
                            await Task.Delay(delayMs, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { break; }

                        delayMs = Math.Min(delayMs * 2, 30_000);
                    }
                }
            }, token);
        }

        /// <summary>
        /// Single COF initialization attempt: waits for caps, then builds COF, RLV and the
        /// initial outfit handler, disposing whatever a previous attempt/connection left behind.
        /// Throws on failure so the caller can retry.
        /// </summary>
        private async Task InitializeCOFAsync(GridClient client, CancellationToken token)
        {
            // Wait for simulator capabilities (necessary for Appearance/GetCurrentOutfitFolder)
            if (!await WaitForSimulatorCapabilitiesAsync(client, TimeSpan.FromSeconds(10), token).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Simulator capabilities not ready");
            }

            var cof = new OutfitManager(this);
            try
            {
                // Caps are already available but SimChanged already fired before OutfitManager
                // was constructed, so Simulator_OnCapabilitiesReceived never hooked up.
                // Explicitly initialize COF now.
                if (!await cof.InitializeAsync(token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("COF.InitializeAsync failed");
                }
            }
            catch
            {
                cof.Dispose();
                throw;
            }

            // Swap in the new instances, then dispose the ones from a previous connection so
            // their event subscriptions don't linger.
            var oldCof = COF;
            var oldRlv = RLV;
            var oldHandler = _initialOutfitHandler;

            COF = cof;
            // Now it's safe to initialize RLV and the managers that depend on COF
            RLV = new RlvManager(this);
            (oldHandler as IDisposable)?.Dispose();
            _initialOutfitHandler = new InitialOutfitHandler(client, COF);

            oldRlv?.Dispose();
            oldCof?.Dispose();
        }

        private void IMSessions_SessionOpened(object? sender, IMSessionEventArgs e)
        {
            // default: no-op; UI can subscribe to instance.IMSessions.SessionOpened
        }

        private void IMSessions_SessionClosed(object? sender, IMSessionEventArgs e)
        {
            // default: no-op
        }

        private void IMSessions_TypingStarted(object? sender, IMTypingEventArgs e)
        {
            // could be used to show typing indicators at UI level
        }

        private void IMSessions_TypingStopped(object? sender, IMTypingEventArgs e)
        {
            // could be used to clear typing indicators
        }

        private void InitializeClient(GridClient client)
        {
            client.Settings.Agent.MultipleSims = true;
            client.Settings.Agent.FastRegionCrossing = true;

            client.Settings.World.UseInterpolationTimer = false;
            client.Settings.World.AlwaysRequestObjects = true;
            client.Settings.World.AlwaysDecodeObjects = true;
            client.Settings.World.TrackObjects = true;
            client.Settings.Packets.EnableSimStats = true;
            client.Settings.Agent.SendThrottle = true;
            client.Settings.Agent.SendUpdates = true;
            client.Settings.World.StoreLandPatches = true;

            client.Settings.AssetCache.Enabled = true;
            client.Settings.AssetCache.Dir = Path.Combine(UserDir, "cache");
            client.Assets.Cache.AutoPruneEnabled = false;
            client.Assets.Cache.ComputeAssetCacheFilename = ComputeCacheName;

            client.Throttle.Total = 5000000f;
            client.Settings.Packets.ThrottleOutgoing = false;
            client.Settings.Timing.LoginTimeout = 120 * 1000;
            client.Settings.Timing.SimulatorTimeout = 180 * 1000;
            client.Settings.TexturePipeline.MaxConcurrentDownloads = 20;

            client.Self.Movement.AutoResetControls = false;
            client.Self.Movement.UpdateInterval = 250;

            RegisterClientEvents(client);
        }

        private void RegisterClientEvents(GridClient client)
        {
            client.Groups.CurrentGroups += Groups_CurrentGroups;
            client.Groups.GroupLeaveReply += Groups_GroupLeaveReply;
            client.Groups.GroupDropped += Groups_GroupDropped;
            client.Groups.GroupJoinedReply += Groups_GroupsChanged;
            client.Network.LoginProgress += Network_LoginProgress;
            SeedCapsRetryGuard.Register(client);
            if (NetCom != null)
            {
                NetCom.ClientConnected += NetCom_ClientConnected;
                ClientChanged += NetCom.Instance_ClientChanged;
            }
        }

        private void UnregisterClientEvents(GridClient client)
        {
            client.Groups.CurrentGroups -= Groups_CurrentGroups;
            client.Groups.GroupLeaveReply -= Groups_GroupLeaveReply;
            client.Groups.GroupDropped -= Groups_GroupDropped;
            client.Groups.GroupJoinedReply -= Groups_GroupsChanged;
            client.Network.LoginProgress -= Network_LoginProgress;
            SeedCapsRetryGuard.Unregister(client);
            if (NetCom != null)
            {
                NetCom.ClientConnected -= NetCom_ClientConnected;
                ClientChanged -= NetCom.Instance_ClientChanged;
            }
        }

        public virtual void Reconnect()
        {
            ShowNotificationInChat("Attempting to reconnect...", ChatBufferTextStyle.StatusDarkBlue);
            Logger.Info("Attempting to reconnect", Client);
            GridClient oldClient = Client;
            
            // Properly shutdown and dispose the old client before creating a new one
            try
            {
                UnregisterClientEvents(oldClient);
                
                if (oldClient?.Network != null)
                {
                    try
                    {
                        oldClient.Network.Shutdown(NetworkManager.DisconnectType.ClientInitiated);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Failed to shutdown old client network", ex);
                    }
                }
                
                try
                {
                    oldClient?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Warn("Failed to dispose old client", ex);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to cleanup old client during reconnect", ex);
            }
            
            Client = new GridClient();
            InitializeClient(Client);
            lock (_groupsLock) { Groups.Clear(); _pendingNoticeSettings.Clear(); }

            try
            {
                // ClientChanged fans out to every UI console and loaded plugin. One misbehaving
                // subscriber must not prevent the login attempt below - that's the one thing that
                // actually has to happen for reconnect to succeed.
                OnClientChanged(new ClientChangedEventArgs(oldClient!, Client));
            }
            catch (Exception ex)
            {
                Logger.Error("A ClientChanged subscriber threw during reconnect", ex, Client);
            }

            try
            {
                NetCom.Login();
            }
            catch (Exception ex)
            {
                // NetCom.Login() normally reports failure via ClientLoginStatus rather than
                // throwing, so reaching here means something unexpected broke before that event
                // could fire. Log it so it doesn't look like reconnect silently did nothing.
                Logger.Error("Reconnect failed to start a login attempt", ex, Client);
            }
        }

        public virtual void CleanUp()
        {
            MarkEndExecution();

            // cancel COF init task if running
            try
            {
                _cofInitCts?.Cancel();
                _cofInitCts?.Dispose();
                _cofInitCts = null;
            }
            catch { }

            if (COF != null)
            {
                COF.Dispose();
                COF = null!;
            }

            if (Names != null)
            {
                Names.Dispose();
                Names = null!;
            }

            if (GridManger != null)
            {
                GridManger.Dispose();
                GridManger = null!;
            }

            if (RLV != null)
            {
                RLV.Dispose();
                RLV = null!;
            }

            if (Client != null)
            {
                UnregisterClientEvents(Client);
            }

            if (Movement != null)
            {
                Movement.Dispose();
                Movement = null!;
            }
            if (CommandsManager != null)
            {
                CommandsManager.Dispose();
                CommandsManager = null!;
            }
            if (MediaManager != null)
            {
                MediaManager.Dispose();
                MediaManager = null!;
            }
            if (State != null)
            {
                State.Dispose();
                State = null!;
            }
            if (IMSessions != null)
            {
                IMSessions.Dispose();
                IMSessions = null!;
            }
            if (NetCom != null)
            {
                NetCom.Dispose();
                NetCom = null!;
            }
            Logger.Debug("RadegastInstance finished cleaning up.");
        }

        private void NetCom_ClientConnected(object? sender, EventArgs e)
        {
            Client.Self.RequestMuteList();

            try
            {
                // Start COF initialization now that we've connected to a simulator
                EnsureCOFInitialized(Client);
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to start COF initialization on client connected", ex, Client);
            }
        }

        private void Network_LoginProgress(object? sender, LoginProgressEventArgs e)
        {
            if (e.Status != LoginStatus.ConnectingToSim) return;
            try
            {
                if (!Directory.Exists(ClientDir))
                {
                    Directory.CreateDirectory(ClientDir);
                }
                ClientSettings = new Settings(Path.Combine(ClientDir, "client_settings.xml"));
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to create client directory", ex);
            }
        }

        private void Groups_GroupsChanged(object? sender, EventArgs e)
        {
            Client.Groups.RequestCurrentGroups();
        }

        private void Groups_GroupLeaveReply(object? sender, GroupOperationEventArgs e)
        {
            if (e.Success)
            {
                lock (_groupsLock)
                {
                    Groups.Remove(e.GroupID);
                    _pendingNoticeSettings.Remove(e.GroupID);
                }
            }
            Client.Groups.RequestCurrentGroups();
        }

        private void Groups_GroupDropped(object? sender, GroupDroppedEventArgs e)
        {
            lock (_groupsLock)
            {
                Groups.Remove(e.GroupID);
                _pendingNoticeSettings.Remove(e.GroupID);
            }
            Client.Groups.RequestCurrentGroups();
        }

        /// <summary>
        /// Save whether this avatar receives notices from <paramref name="groupId"/> and
        /// whether the group is listed on the profile. Updates the local cache immediately
        /// and tells the simulator. A membership refresh that still carries the old flags
        /// does not undo the change.
        /// </summary>
        public void UpdateGroupNoticeSettings(UUID groupId, bool acceptNotices, bool listInProfile)
        {
            lock (_groupsLock)
            {
                _pendingNoticeSettings[groupId] = (acceptNotices, listInProfile);
                GroupNotices.TryStore(Groups, groupId, acceptNotices, listInProfile);
            }

            Client.Groups.SetGroupAcceptNotices(groupId, acceptNotices, listInProfile);
        }

        /// <summary>
        /// False when the sending group's membership has notices turned off.
        /// Notices for a group we have not heard about yet are left alone.
        /// </summary>
        public bool ShouldPresentGroupNotice(InstantMessage msg)
        {
            lock (_groupsLock)
            {
                return GroupNotices.ShouldPresent(Groups, msg);
            }
        }

        private void Groups_CurrentGroups(object? sender, CurrentGroupsEventArgs e)
        {
            // Merge incoming groups into the existing dictionary rather than replacing
            // it. The server may deliver the complete membership set across multiple
            // successive AgentGroupDataUpdate events (observed for accounts that hold
            // more groups than the legacy cap, e.g. 72+). Replacing on each event
            // would discard previously-received entries and leave the list truncated.
            try
            {
                lock (_groupsLock)
                {
                    foreach (var kv in e.Groups)
                    {
                        Groups[kv.Key] = GroupNotices.MergeMembership(kv.Key, kv.Value, _pendingNoticeSettings);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to merge current groups: " + ex.Message, Client);
            }
        }

        public static string ComputeCacheName(string cacheDir, UUID assetID)
        {
            string fileName = assetID.ToString();
            string dir = cacheDir
                         + Path.DirectorySeparatorChar + fileName.Substring(0, 1)
                         + Path.DirectorySeparatorChar + fileName.Substring(1, 1);
            try
            {
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch
            {
                return Path.Combine(cacheDir, fileName);
            }
            return Path.Combine(dir, fileName);
        }

        public static string SafeFileName(string fileName)
        {
            return Path.GetInvalidFileNameChars().Aggregate(fileName, (current, lDisallowed) => current.Replace(lDisallowed.ToString(), "_"));
        }

        public string ChatFileName(string session)
        {
            var chatLogDir = GlobalSettings["chat_log_dir"]?.AsString();

            if (string.IsNullOrWhiteSpace(chatLogDir))
            {
                chatLogDir = UserDir;
            }

            if (string.IsNullOrWhiteSpace(chatLogDir))
            {
                chatLogDir = Environment.CurrentDirectory;
            }

            var clientName = SafeFileName(Client.Self.Name);
            if (!string.IsNullOrWhiteSpace(clientName))
            {
                chatLogDir = Path.Combine(chatLogDir, clientName);
            }

            if (!Directory.Exists(chatLogDir))
            {
                Directory.CreateDirectory(chatLogDir);
            }

            var fileName = SafeFileName(session);
            return Path.Combine(chatLogDir, fileName);
        }

        public void LogClientMessage(string sessionName, string message)
        {
            if (GlobalSettings["disable_chat_im_log"]) return;

            lock (_lockChatLog)
            {
                try
                {
                    File.AppendAllText(ChatFileName(sessionName),
                        DateTime.Now.ToString("[yyyy/MM/dd HH:mm:ss] ") + message + Environment.NewLine);
                }
                catch (Exception) { }
            }
        }

        protected virtual void InitializeAppData()
        {
            try
            {
                UserDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);
                if (!Directory.Exists(UserDir))
                {
                    Directory.CreateDirectory(UserDir);
                }
            }
            catch (Exception)
            {
                UserDir = Environment.CurrentDirectory;
            }
            GlobalLogFile = Path.Combine(UserDir, $"{AppName}.log");
            GlobalSettings = new Settings(Path.Combine(UserDir, "settings.xml"));
        }

        public abstract void ShowNotificationInChat(string message, ChatBufferTextStyle style = ChatBufferTextStyle.ObjectChat, bool highlight = false);
        public abstract void AddNotification(INotification notification);
        public abstract void RemoveNotification(INotification notification);
        public abstract void ShowAgentProfile(string agentName, UUID agentID);
        public abstract void ShowGroupProfile(UUID groupId);
        public abstract void ShowLocation(string region, int x, int y, int z);
        public abstract void RegisterContextAction(Type omvType, string label, EventHandler handler);
        public abstract void DeregisterContextAction(Type omvType, string label);

        public static void ThreadExceptionHandler(object? sender, UnhandledExceptionEventArgs args)
        {
            Exception e = (Exception)args.ExceptionObject;
            Logger.Critical("Unhandled thread exception: "
                + e.Message + Environment.NewLine
                + e.StackTrace + Environment.NewLine);
        }

        #region World time
        private void GetWorldTimeZone()
        {
            try
            {
                foreach (TimeZoneInfo tz in TimeZoneInfo.GetSystemTimeZones())
                {
                    if (tz.Id == "Pacific Standard Time" || tz.Id == "America/Los_Angeles")
                    {
                        WordTimeZone = tz;
                        break;
                    }
                }
            }
            catch (Exception) { }
        }

        public DateTime GetWorldTime()
        {
            DateTime now;

            try
            {
                now = WordTimeZone != null ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, WordTimeZone) : DateTime.UtcNow.AddHours(-7);
            }
            catch (Exception)
            {
                now = DateTime.UtcNow.AddHours(-7);
            }

            return now;
        }

        #endregion World time

        #region Crash reporting

        private FileStream? MarkerLock = null;
        private readonly object _lockChatLog = new object();

        public bool AnotherInstanceRunning()
        {
            // We have successfully obtained lock
            if (MarkerLock?.CanWrite == true)
            {
                Logger.Debug("No other instances detected, marker file already locked");
                return MonoRuntime;
            }

            try
            {
                MarkerLock = new FileStream(CrashMarkerFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Logger.Debug($"Successfully created and locked marker file {CrashMarkerFileName}");
                return MonoRuntime;
            }
            catch
            {
                MarkerLock = null;
                Logger.Debug($"Another instance detected, marker file {CrashMarkerFileName} locked");
                return true;
            }
        }

        public LastExecStatus GetLastExecStatus()
        {
            // Crash marker file found and is not locked by us
            if (File.Exists(CrashMarkerFileName) && MarkerLock == null)
            {
                Logger.Debug($"Found crash marker file {CrashMarkerFileName}");
                return LastExecStatus.OtherCrash;
            }
            else
            {
                Logger.Debug($"No crash marker file {CrashMarkerFileName} found");
                return LastExecStatus.Normal;
            }
        }

        public void MarkStartExecution()
        {
            Logger.Debug($"Marking start of execution run, creating file: {CrashMarkerFileName}");
            try
            {
                File.Create(CrashMarkerFileName).Dispose();
            }
            catch { }
        }

        public void MarkEndExecution()
        {
            Logger.Debug($"Marking end of execution run, deleting file: {CrashMarkerFileName}");
            try
            {
                if (MarkerLock != null)
                {
                    MarkerLock.Close();
                    MarkerLock.Dispose();
                    MarkerLock = null;
                }

                File.Delete(CrashMarkerFileName);
            }
            catch { }
        }

        #endregion Crash reporting

        private async Task<bool> WaitForSimulatorCapabilitiesAsync(GridClient client, TimeSpan timeout, CancellationToken token)
        {
            if (client == null) return false;

            // Ensure we have a current simulator
            if (client.Network?.CurrentSim == null)
            {
                var tcsSim = new TaskCompletionSource<bool>();
                EventHandler<SimChangedEventArgs>? simHandler = null;
                simHandler = (s, e) =>
                {
                    if (client.Network?.CurrentSim != null)
                    {
                        client.Network.SimChanged -= simHandler!;
                        tcsSim.TrySetResult(true);
                    }
                };

                client.Network!.SimChanged += simHandler!;
                var completedSim = await Task.WhenAny(tcsSim.Task, Task.Delay(timeout, token)).ConfigureAwait(false);
                client.Network.SimChanged -= simHandler;
                if (completedSim != tcsSim.Task) return false;
            }

            var sim = client.Network.CurrentSim;
            if (sim == null) return false;

            var caps = sim.Caps;
            if (caps == null) return false;

            // If capabilities were already received before we got here (common when
            // NetCom_ClientConnected fires after the initial CAPS exchange), return
            // immediately rather than waiting for an event that will never fire again.
            if (caps.Capabilities().Any())
            {
                return true;
            }

            var tcs = new TaskCompletionSource<bool>();
            EventHandler<CapabilitiesReceivedEventArgs>? capsHandler = null;
            capsHandler = (s, e) =>
            {
                if (e.Simulator == sim)
                {
                    caps.CapabilitiesReceived -= capsHandler!;
                    tcs.TrySetResult(true);
                }
            };

            caps.CapabilitiesReceived += capsHandler;

            // Re-check after subscribing to close the race window between the Any() check
            // above and registering the handler.
            if (caps.Capabilities().Any())
            {
                caps.CapabilitiesReceived -= capsHandler;
                return true;
            }

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout, token)).ConfigureAwait(false);
            caps.CapabilitiesReceived -= capsHandler;
            return completed == tcs.Task;
        }
    }

    #region Event classes
    public class ClientChangedEventArgs : EventArgs
    {
        public GridClient OldClient { get; }
        public GridClient Client { get; }

        public ClientChangedEventArgs(GridClient OldClient, GridClient Client)
        {
            this.OldClient = OldClient;
            this.Client = Client;
        }
    }
    #endregion Event classes
}
