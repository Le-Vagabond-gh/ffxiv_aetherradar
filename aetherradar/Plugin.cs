using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Lumina.Excel.Sheets;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using LgbFile = Lumina.Data.Files.LgbFile;
using LayerCommon = Lumina.Data.Parsing.Layer.LayerCommon;
using LayerEntryType = Lumina.Data.Parsing.Layer.LayerEntryType;

namespace aetherradar
{
    public sealed class Plugin : IDalamudPlugin
    {
        public string Name => "Aether Radar";
        private const string CommandName = "/aetherradar";

        private IDalamudPluginInterface PluginInterface { get; init; }
        private ICommandManager CommandManager { get; init; }
        public Configuration Configuration { get; init; }
        public WindowSystem WindowSystem = new("AetherRadar");
        private ConfigWindow ConfigWindow { get; init; }
        private IconPickerWindow IconPickerWindow { get; init; }

        // Aether current names in all supported languages
        private static readonly HashSet<string> AetherCurrentNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "aether current",   // English
            "風脈の泉",          // Japanese
            "windätherquelle",  // German
            "vent éthéré"       // French
        };

        // Cache of all aether currents by RowId for unlock checking
        private Dictionary<uint, AetherCurrent> aetherCurrentsById = new();
        // Cache EObj DataId -> AetherCurrent mapping (built from EObj sheet)
        private Dictionary<uint, AetherCurrent> aetherCurrentsByEObjId = new();

        // Map marker tracking - cached to avoid redundant lookups each frame
        private string cachedZoneName = "";
        private uint cachedTerritoryId = 0;
        private List<AetherCurrentData.AetherCurrentLocation>? cachedCurrents = null;
        private float cachedSizeFactor = 0;
        private int cachedOffsetX = 0;
        private int cachedOffsetY = 0;

        // Field aether current positions read from each zone's layout files,
        // keyed by territory. Positions never change, so each zone is read once.
        // Whether a current is collected is checked every time the map is drawn.
        private readonly Dictionary<uint, List<(Vector3 Position, AetherCurrent Current)>> layoutCurrentsByTerritory = new();

        // Layout files that can hold event objects such as aether currents
        private static readonly string[] LayoutFileNames = { "planevent.lgb", "planlive.lgb", "planmap.lgb", "planner.lgb" };

        // Hook into the game's own CreateMapMarkers to add our markers inside
        // the game's normal flow, avoiding timing issues that cause crashes.
        private Hook<AgentMap.Delegates.CreateMapMarkers>? createMapMarkersHook;

        // Tooltip string allocated in unmanaged memory so the pointer stays valid
        // after the hook returns. AddMapMarker stores the pointer, not a copy.
        private nint tooltipPtr;

        public Plugin(
            IDalamudPluginInterface pluginInterface,
            ICommandManager commandManager)
        {
            this.PluginInterface = pluginInterface;
            this.CommandManager = commandManager;
            this.PluginInterface.Create<Service>();

            this.Configuration = this.PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
            this.Configuration.Initialize(this.PluginInterface);

            // Allocate tooltip string in unmanaged memory - AddMapMarker stores the
            // raw pointer (doesn't copy), so it must outlive the hook call.
            var tooltipBytes = Encoding.UTF8.GetBytes("Aether Current\0");
            tooltipPtr = Marshal.AllocHGlobal(tooltipBytes.Length);
            Marshal.Copy(tooltipBytes, 0, tooltipPtr, tooltipBytes.Length);

            // Build aether current lookup
            BuildAetherCurrentCache();

            ConfigWindow = new ConfigWindow(this);
            IconPickerWindow = new IconPickerWindow(this.Configuration, this);
            WindowSystem.AddWindow(ConfigWindow);
            WindowSystem.AddWindow(IconPickerWindow);

            this.CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "Open Aether Radar settings"
            });

            this.PluginInterface.UiBuilder.OpenConfigUi += DrawConfigUI;
            this.PluginInterface.UiBuilder.Draw += DrawUI;

            // Hook the game's CreateMapMarkers to inject our custom markers inside
            // the game's own marker creation flow. This is how other plugins (VanillaPlus,
            // SimpleMapTracker) safely add markers without causing crashes.
            try
            {
                unsafe
                {
                    createMapMarkersHook = Service.GameInteropProvider.HookFromAddress<AgentMap.Delegates.CreateMapMarkers>(
                        (nint)AgentMap.MemberFunctionPointers.CreateMapMarkers, CreateMapMarkersDetour);
                }
            }
            catch (Exception ex)
            {
                Service.PluginLog.Error(ex, "Failed to hook CreateMapMarkers");
            }
            createMapMarkersHook?.Enable();
            Service.ClientState.TerritoryChanged += OnTerritoryChanged;

            if (Configuration.CheckForUpdates)
                UpdateChecker.CheckForUpdate();

            Service.PluginLog.Info("Aether Radar initialized");
        }

        private void OnTerritoryChanged(uint territoryId)
        {
            cachedZoneName = "";
            cachedTerritoryId = 0;
            cachedCurrents = null;
            cachedSizeFactor = 0;
            cachedOffsetX = 0;
            cachedOffsetY = 0;
        }

        /// <summary>
        /// Hooked into the game's own CreateMapMarkers function.
        /// Calls the original first (game creates its markers), then adds our
        /// custom aether current markers on top. This runs inside the game's
        /// normal marker creation flow, avoiding the timing issues that caused
        /// crashes with AddonLifecycle Pre/PostRequestedUpdate hooks.
        /// </summary>
        private unsafe void CreateMapMarkersDetour(AgentMap* agentMap, bool omitAetherytes)
        {
            try
            {
                // Always call the original first
                createMapMarkersHook!.Original(agentMap, omitAetherytes);

                // The game calls CreateMapMarkers twice: once with true (omit aetherytes),
                // once with false. Only add our markers on the second call (like VanillaPlus).
                if (omitAetherytes) return;

                if (!Configuration.Enabled || !Configuration.ShowStaticMapMarkers)
                    return;

                var territoryId = agentMap->SelectedTerritoryId;
                if (territoryId == 0)
                    return;

                // Refresh cache if territory changed
                if (territoryId != cachedTerritoryId || cachedCurrents == null)
                {
                    cachedTerritoryId = territoryId;
                    cachedZoneName = GetZoneNameForTerritory(territoryId);
                    cachedCurrents = AetherCurrentData.GetFieldCurrents(cachedZoneName);

                    var territorySheet = Service.DataManager.GetExcelSheet<TerritoryType>();
                    var territory = territorySheet?.GetRow(territoryId);
                    if (territory != null)
                    {
                        var map = territory.Value.Map.Value;
                        cachedSizeFactor = map.SizeFactor / 100.0f;
                        cachedOffsetX = map.OffsetX;
                        cachedOffsetY = map.OffsetY;
                    }

                    if (Configuration.DebugLogging)
                        Service.PluginLog.Debug($"Cached map data for zone: {cachedZoneName}, territory: {territoryId}");
                }

                // The AreaMap addon pre-allocates a limited number of visual nodes for
                // markers. The marker array holds 132, but the addon may have fewer nodes.
                // Adding too many markers causes the game to access null nodes and crash
                // (native access violation in AtkResNode.InitializeTimeline).
                // Cap at 100 total to leave safe headroom for the addon's node pool.
                const int safeMarkerLimit = 100;
                if (agentMap->MapMarkerCount >= safeMarkerLimit)
                    return;

                var remainingSlots = safeMarkerLimit - agentMap->MapMarkerCount;
                uint iconId = Configuration.MapMarkerIconId;
                var tooltip = (byte*)tooltipPtr;
                var added = 0;

                // Preferred: real positions from the game's layout files, so each pin
                // is tied to a specific aether current and collected ones can be hidden.
                var layoutCurrents = GetLayoutCurrents(territoryId);
                if (layoutCurrents.Count > 0)
                {
                    foreach (var (position, current) in layoutCurrents)
                    {
                        if (added >= remainingSlots)
                            break;

                        if (!Configuration.ShowCollected && IsCollected(current))
                            continue;

                        if (float.IsNaN(position.X) || float.IsInfinity(position.X) ||
                            float.IsNaN(position.Z) || float.IsInfinity(position.Z))
                            continue;

                        if (agentMap->AddMapMarker(position, iconId, 0, tooltip, 3, 0))
                            added++;
                    }
                    return;
                }

                // Fallback: the built-in coordinate list. These pins can't be matched
                // to a specific current, so they show regardless of collection state.
                if (cachedCurrents == null || cachedCurrents.Count == 0)
                    return;

                // Skip if map data is invalid (size factor 0 would cause division by zero -> NaN/Infinity positions)
                if (cachedSizeFactor <= 0)
                    return;

                foreach (var current in cachedCurrents)
                {
                    if (added >= remainingSlots)
                        break;

                    var worldPos = MapToWorld(current.X, current.Y, cachedSizeFactor, cachedOffsetX, cachedOffsetY);

                    // Guard against invalid positions that would crash the game's renderer
                    if (float.IsNaN(worldPos.X) || float.IsInfinity(worldPos.X) ||
                        float.IsNaN(worldPos.Z) || float.IsInfinity(worldPos.Z))
                        continue;

                    if (agentMap->AddMapMarker(worldPos, iconId, 0, tooltip, 3, 0))
                        added++;
                }
            }
            catch (Exception ex)
            {
                if (Configuration.DebugLogging)
                    Service.PluginLog.Debug(ex, "Map marker hook failed");
            }
        }

        /// <summary>
        /// Reads the field aether currents placed in a zone from its layout (.lgb) files.
        /// Each aether current in the field is an event object whose EObj row links to
        /// an AetherCurrent row, which is what the unlock check needs.
        /// Quest-reward currents have no field object and are therefore not included.
        /// </summary>
        private List<(Vector3 Position, AetherCurrent Current)> GetLayoutCurrents(uint territoryId)
        {
            if (layoutCurrentsByTerritory.TryGetValue(territoryId, out var cached))
                return cached;

            var result = new List<(Vector3 Position, AetherCurrent Current)>();
            var seen = new HashSet<uint>();

            try
            {
                var territorySheet = Service.DataManager.GetExcelSheet<TerritoryType>();
                var territory = territorySheet?.GetRow(territoryId);
                if (territory != null)
                {
                    // Bg looks like "ffxiv/sea_s1/fld/s1f1/level/s1f1"
                    var bg = territory.Value.Bg.ExtractText();
                    var levelIndex = bg.IndexOf("/level/", StringComparison.Ordinal);
                    if (levelIndex > 0)
                    {
                        var levelPath = $"bg/{bg[..levelIndex]}/level/";
                        foreach (var fileName in LayoutFileNames)
                        {
                            LgbFile? lgb;
                            try
                            {
                                lgb = Service.DataManager.GetFile<LgbFile>(levelPath + fileName);
                            }
                            catch (Exception ex)
                            {
                                // One unreadable file shouldn't stop the others from being read
                                if (Configuration.DebugLogging)
                                    Service.PluginLog.Debug(ex, $"Could not read {levelPath}{fileName}");
                                continue;
                            }
                            if (lgb?.Layers == null)
                                continue;

                            foreach (var layer in lgb.Layers)
                            {
                                if (layer.InstanceObjects == null)
                                    continue;

                                foreach (var instance in layer.InstanceObjects)
                                {
                                    if (instance.AssetType != LayerEntryType.EventObject)
                                        continue;
                                    if (instance.Object is not LayerCommon.EventInstanceObject eventObject)
                                        continue;
                                    if (!aetherCurrentsByEObjId.TryGetValue(eventObject.ParentData.BaseId, out var current))
                                        continue;
                                    if (!seen.Add(current.RowId))
                                        continue;

                                    var t = instance.Transform.Translation;
                                    result.Add((new Vector3(t.X, t.Y, t.Z), current));
                                }
                            }
                        }
                    }
                }

                if (Configuration.DebugLogging)
                    Service.PluginLog.Debug($"Found {result.Count} field aether currents in layout files for territory {territoryId}");
            }
            catch (Exception ex)
            {
                if (Configuration.DebugLogging)
                    Service.PluginLog.Error(ex, $"Failed to read layout files for territory {territoryId}");
            }

            layoutCurrentsByTerritory[territoryId] = result;
            return result;
        }

        private bool IsCollected(AetherCurrent current)
        {
            try
            {
                return Service.UnlockState.IsAetherCurrentUnlocked(current);
            }
            catch (Exception ex)
            {
                if (Configuration.DebugLogging)
                    Service.PluginLog.Error(ex, $"Error checking unlock state for AetherCurrent {current.RowId}");
                return false;
            }
        }

        private string GetZoneNameForTerritory(uint territoryId)
        {
            try
            {
                var territorySheet = Service.DataManager.GetExcelSheet<TerritoryType>();
                var territory = territorySheet?.GetRow(territoryId);

                if (territory != null)
                {
                    var placeName = territory.Value.PlaceName.Value;
                    return placeName.Name.ExtractText();
                }
            }
            catch (Exception ex)
            {
                if (Configuration.DebugLogging)
                    Service.PluginLog.Error(ex, "Failed to get zone name");
            }

            return "";
        }

        private Vector3 MapToWorld(float mapX, float mapY, float sizeFactor, int offsetX, int offsetY)
        {
            // Inverse of the WorldToMap formula:
            // mapX = (worldX - offsetX) * sizeFactor / 50.0f + 21.5f
            // Solving for worldX:
            // worldX = (mapX - 21.5f) * 50.0f / sizeFactor + offsetX
            var worldX = (mapX - 21.5f) * 50.0f / sizeFactor + offsetX;
            var worldZ = (mapY - 21.5f) * 50.0f / sizeFactor + offsetY;

            return new Vector3(worldX, 0, worldZ);
        }

        // Track which DataIds we've already logged (to avoid spam)
        private HashSet<uint> loggedDataIds = new();

        private void BuildAetherCurrentCache()
        {
            try
            {
                var sheet = Service.DataManager.GetExcelSheet<AetherCurrent>();
                if (sheet == null) return;

                foreach (var row in sheet)
                {
                    if (row.RowId == 0) continue;
                    aetherCurrentsById[row.RowId] = row;
                }

                // Try to build EObj -> AetherCurrent mapping
                var eobjSheet = Service.DataManager.GetExcelSheet<EObj>();
                if (eobjSheet != null)
                {
                    foreach (var eobj in eobjSheet)
                    {
                        // EObj has a Data field that might reference AetherCurrent
                        var dataRef = eobj.Data.RowId;
                        if (dataRef != 0 && aetherCurrentsById.ContainsKey(dataRef))
                        {
                            aetherCurrentsByEObjId[eobj.RowId] = aetherCurrentsById[dataRef];
                        }
                    }
                }

                Service.PluginLog.Info($"Cached {aetherCurrentsById.Count} aether currents, {aetherCurrentsByEObjId.Count} EObj mappings");
            }
            catch (Exception ex)
            {
                Service.PluginLog.Error(ex, "Failed to build aether current cache");
            }
        }

        private bool IsAetherCurrentUnlocked(uint dataId, bool debugLog = false)
        {
            AetherCurrent? current = null;
            string matchType = "";

            // Try direct RowId match first
            if (aetherCurrentsById.TryGetValue(dataId, out var byRowId))
            {
                current = byRowId;
                matchType = "RowId";
            }
            // Try EObj mapping
            else if (aetherCurrentsByEObjId.TryGetValue(dataId, out var byEObj))
            {
                current = byEObj;
                matchType = "EObj";
            }

            if (current.HasValue)
            {
                try
                {
                    var unlocked = Service.UnlockState.IsAetherCurrentUnlocked(current.Value);
                    if (debugLog && !loggedDataIds.Contains(dataId))
                    {
                        Service.PluginLog.Debug($"AetherCurrent DataId={dataId} matched via {matchType}, RowId={current.Value.RowId}, Unlocked={unlocked}");
                        loggedDataIds.Add(dataId);
                    }
                    return unlocked;
                }
                catch (Exception ex)
                {
                    if (debugLog)
                        Service.PluginLog.Error(ex, $"Error checking unlock state for DataId={dataId}");
                    return false;
                }
            }

            // No match found - log once per unique DataId
            if (debugLog && !loggedDataIds.Contains(dataId))
            {
                Service.PluginLog.Debug($"No AetherCurrent found for DataId={dataId} (not in RowId or EObj cache)");
                loggedDataIds.Add(dataId);
            }
            return false;
        }

        private void OnCommand(string command, string args)
        {
            ConfigWindow.IsOpen = true;
        }

        public void DrawConfigUI()
        {
            ConfigWindow.IsOpen = true;
        }

        public void OpenIconPicker()
        {
            IconPickerWindow.IsOpen = true;
        }

        public void RefreshMapMarkers()
        {
            // Invalidate cache so marker data is re-fetched on next update
            cachedCurrents = null;
            cachedTerritoryId = 0;
        }

        public void DrawUI()
        {
            this.WindowSystem.Draw();

            if (!Configuration.Enabled)
                return;

            // Only draw overlay when logged in
            if (Service.ObjectTable.LocalPlayer == null)
                return;

            DrawAetherCurrentOverlay();
        }

        private void DrawAetherCurrentOverlay()
        {
            var playerPos = Service.ObjectTable.LocalPlayer!.Position;
            var aetherCurrents = new List<(string name, Vector3 pos, float distance, string direction, bool collected)>();

            // Scan for aether currents in the object table
            foreach (var obj in Service.ObjectTable)
            {
                if (obj == null)
                    continue;

                // Aether currents are EventObj type
                if (obj.ObjectKind != ObjectKind.EventObj)
                    continue;

                var name = obj.Name.TextValue;
                if (string.IsNullOrEmpty(name))
                    continue;

                if (!IsAetherCurrent(name))
                    continue;

                var objPos = obj.Position;
                var distance = Vector3.Distance(playerPos, objPos);

                // Skip if beyond max distance (0 or less means unlimited)
                if (Configuration.MaxDisplayDistance > 0 && distance > Configuration.MaxDisplayDistance)
                    continue;

                // Check if this specific current is collected
                var dataId = obj.DataId;
                bool isCollected = IsAetherCurrentUnlocked(dataId, Configuration.DebugLogging);

                // Skip collected unless ShowCollected is enabled
                if (isCollected && !Configuration.ShowCollected)
                    continue;

                var direction = GetCardinalDirection(playerPos, objPos);
                aetherCurrents.Add((name, objPos, distance, direction, isCollected));
            }

            if (aetherCurrents.Count == 0)
                return;

            // Draw list overlay window
            if (Configuration.ShowList)
            {
                var flags = ImGuiWindowFlags.AlwaysAutoResize |
                            ImGuiWindowFlags.NoSavedSettings |
                            ImGuiWindowFlags.NoFocusOnAppearing |
                            ImGuiWindowFlags.NoBringToFrontOnFocus |
                            ImGuiWindowFlags.NoCollapse;

                if (Configuration.LockListPosition)
                {
                    flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;
                }

                // Default position: top-right under minimap (roughly)
                var io = ImGui.GetIO();
                ImGui.SetNextWindowPos(new Vector2(io.DisplaySize.X - 220, 180), ImGuiCond.FirstUseEver);
                ImGui.SetNextWindowBgAlpha(0.7f);

                if (ImGui.Begin("Aether Currents Nearby", flags))
                {
                    foreach (var (name, pos, distance, direction, collected) in aetherCurrents)
                    {
                        var text = "";

                        if (Configuration.ShowDistance && Configuration.ShowDirection)
                            text = $"{distance:F0}y {direction}";
                        else if (Configuration.ShowDistance)
                            text = $"{distance:F0}y";
                        else if (Configuration.ShowDirection)
                            text = direction;

                        // Color based on distance and collection status
                        Vector4 color;
                        if (collected)
                            color = new Vector4(0.5f, 0.5f, 0.5f, 1.0f); // Gray - collected
                        else if (distance < 30)
                            color = new Vector4(0.3f, 1.0f, 0.3f, 1.0f); // Green - very close
                        else if (distance < 60)
                            color = new Vector4(1.0f, 1.0f, 0.3f, 1.0f); // Yellow - close
                        else
                            color = new Vector4(1.0f, 1.0f, 1.0f, 1.0f); // White - far

                        var prefix = collected ? "[x] " : "    ";
                        ImGui.TextColored(color, $"{prefix}{text}");

                        if (Configuration.ShowMapCoords)
                        {
                            var mapCoords = WorldToMap(pos);
                            ImGui.SameLine();
                            ImGui.TextDisabled($"({mapCoords.X:F1}, {mapCoords.Y:F1})");
                        }
                    }

                    ImGui.End();
                }
            }

            // Draw screen markers for each aether current
            if (Configuration.ShowMarkers || Configuration.ShowOffscreenIndicators)
            {
                foreach (var (name, pos, distance, direction, collected) in aetherCurrents)
                {
                    DrawScreenMarker(pos, distance, collected, playerPos);
                }
            }
        }

        private void DrawScreenMarker(Vector3 worldPos, float distance, bool collected, Vector3 playerPos)
        {
            var drawList = ImGui.GetBackgroundDrawList();
            var io = ImGui.GetIO();
            var screenCenter = new Vector2(io.DisplaySize.X / 2, io.DisplaySize.Y / 2);

            // Get marker color based on distance and collection status
            uint color;
            if (collected)
                color = 0xFF808080; // Gray (ABGR format)
            else if (distance < 30)
                color = 0xFF00FF00; // Green
            else if (distance < 60)
                color = 0xFF00FFFF; // Yellow
            else
                color = 0xFFFFFFFF; // White

            // Convert world position to screen position
            bool onScreen = Service.GameGui.WorldToScreen(worldPos, out var screenPos);

            // Check if on screen (with some margin)
            float margin = 50f;
            bool inScreenBounds = onScreen &&
                screenPos.X >= margin && screenPos.X <= io.DisplaySize.X - margin &&
                screenPos.Y >= margin && screenPos.Y <= io.DisplaySize.Y - margin;

            if (inScreenBounds && Configuration.ShowMarkers)
            {
                // Draw on-screen marker
                var radius = Math.Max(8f, 20f - (distance / 20f));
                drawList.AddCircleFilled(screenPos, radius, color);
                drawList.AddCircle(screenPos, radius + 2, 0xFF000000, 0, 2f); // Black outline

                // Draw distance text
                if (Configuration.ShowDistance)
                {
                    var text = $"{distance:F0}y";
                    var textSize = ImGui.CalcTextSize(text);
                    var textPos = new Vector2(screenPos.X - textSize.X / 2, screenPos.Y + radius + 4);
                    drawList.AddText(textPos, 0xFFFFFFFF, text);
                }
            }
            else if (Configuration.ShowOffscreenIndicators)
            {
                // Draw off-screen indicator at edge of screen
                DrawOffscreenIndicator(drawList, worldPos, playerPos, color, distance, io.DisplaySize);
            }
        }

        private void DrawOffscreenIndicator(ImDrawListPtr drawList, Vector3 worldPos, Vector3 playerPos, uint color, float distance, Vector2 screenSize)
        {
            // Calculate direction from player to target in world space
            var dirX = worldPos.X - playerPos.X;
            var dirZ = worldPos.Z - playerPos.Z;

            // Get camera forward direction (we'll use a simplified approach based on player facing)
            // Since we don't have direct camera access, use the screen projection approach
            var screenCenter = new Vector2(screenSize.X / 2, screenSize.Y / 2);

            // Try to get a point along the direction to determine screen-space direction
            var nearPoint = playerPos + new Vector3(dirX, 0, dirZ) * 0.1f;
            var farPoint = playerPos + new Vector3(dirX, 0, dirZ) * 100f;

            Service.GameGui.WorldToScreen(nearPoint, out var nearScreen);
            Service.GameGui.WorldToScreen(farPoint, out var farScreen);

            // Calculate screen direction
            var screenDir = farScreen - screenCenter;
            var screenDirLen = MathF.Sqrt(screenDir.X * screenDir.X + screenDir.Y * screenDir.Y);
            if (screenDirLen < 0.001f)
                return;

            screenDir /= screenDirLen;

            // Find edge position
            float edgeMargin = 40f;
            var edgePos = screenCenter;

            // Calculate intersection with screen edges
            float tX = screenDir.X > 0 ? (screenSize.X - edgeMargin - screenCenter.X) / screenDir.X
                                        : (-screenCenter.X + edgeMargin) / screenDir.X;
            float tY = screenDir.Y > 0 ? (screenSize.Y - edgeMargin - screenCenter.Y) / screenDir.Y
                                        : (-screenCenter.Y + edgeMargin) / screenDir.Y;

            float t = MathF.Min(MathF.Abs(tX), MathF.Abs(tY));
            edgePos = screenCenter + screenDir * t;

            // Clamp to screen bounds
            edgePos.X = Math.Clamp(edgePos.X, edgeMargin, screenSize.X - edgeMargin);
            edgePos.Y = Math.Clamp(edgePos.Y, edgeMargin, screenSize.Y - edgeMargin);

            // Draw arrow pointing in direction
            float arrowSize = 15f;
            float angle = MathF.Atan2(screenDir.Y, screenDir.X);

            var tip = edgePos;
            var left = edgePos - new Vector2(
                MathF.Cos(angle - 2.5f) * arrowSize,
                MathF.Sin(angle - 2.5f) * arrowSize);
            var right = edgePos - new Vector2(
                MathF.Cos(angle + 2.5f) * arrowSize,
                MathF.Sin(angle + 2.5f) * arrowSize);

            drawList.AddTriangleFilled(tip, left, right, color);
            drawList.AddTriangle(tip, left, right, 0xFF000000, 2f); // Black outline

            // Draw distance text near arrow
            if (Configuration.ShowDistance)
            {
                var text = $"{distance:F0}y";
                var textSize = ImGui.CalcTextSize(text);
                var textPos = edgePos - screenDir * 25f - new Vector2(textSize.X / 2, textSize.Y / 2);
                drawList.AddText(textPos, 0xFFFFFFFF, text);
            }
        }

        private Vector2 WorldToMap(Vector3 worldPos)
        {
            try
            {
                // Get current territory and map info
                var territoryId = Service.ClientState.TerritoryType;
                var territorySheet = Service.DataManager.GetExcelSheet<TerritoryType>();
                var territory = territorySheet?.GetRow(territoryId);

                if (territory != null)
                {
                    var map = territory.Value.Map.Value;
                    var scale = map.SizeFactor / 100.0f;
                    var offsetX = map.OffsetX;
                    var offsetY = map.OffsetY;

                    // Convert world coordinates to map coordinates
                    // FFXIV formula: mapCoord = (worldCoord - offset) * scale / 50 + 21.5
                    var mapX = (worldPos.X - offsetX) * scale / 50.0f + 21.5f;
                    var mapY = (worldPos.Z - offsetY) * scale / 50.0f + 21.5f;

                    return new Vector2(mapX, mapY);
                }
            }
            catch (Exception ex)
            {
                if (Configuration.DebugLogging)
                    Service.PluginLog.Error(ex, "Failed to convert world to map coordinates");
            }

            // Fallback to raw coordinates if conversion fails
            return new Vector2(worldPos.X, worldPos.Z);
        }

        private static bool IsAetherCurrent(string name)
        {
            return AetherCurrentNames.Contains(name.ToLowerInvariant());
        }

        private static string GetCardinalDirection(Vector3 from, Vector3 to)
        {
            var dx = to.X - from.X;
            var dz = to.Z - from.Z;

            // Normalize
            var length = MathF.Sqrt(dx * dx + dz * dz);
            if (length < 0.001f)
                return "";

            dx /= length;
            dz /= length;

            // Determine direction based on normalized vector
            // In FFXIV: +X is East, -X is West, +Z is South, -Z is North
            var threshold = 0.383f; // sin(22.5 degrees) for 8-direction compass

            string ns = "";
            string ew = "";

            if (dz < -threshold)
                ns = "N";
            else if (dz > threshold)
                ns = "S";

            if (dx > threshold)
                ew = "E";
            else if (dx < -threshold)
                ew = "W";

            return ns + ew;
        }

        public void Dispose()
        {
            createMapMarkersHook?.Dispose();
            Service.ClientState.TerritoryChanged -= OnTerritoryChanged;
            if (tooltipPtr != nint.Zero)
            {
                Marshal.FreeHGlobal(tooltipPtr);
                tooltipPtr = nint.Zero;
            }
            this.WindowSystem.RemoveAllWindows();
            ConfigWindow.Dispose();
            IconPickerWindow.Dispose();
            this.CommandManager.RemoveHandler(CommandName);
            this.PluginInterface.UiBuilder.OpenConfigUi -= DrawConfigUI;
            this.PluginInterface.UiBuilder.Draw -= DrawUI;
            Service.PluginLog.Info("Aether Radar disposed");
        }
    }
}
