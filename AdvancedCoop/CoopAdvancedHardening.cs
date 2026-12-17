using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.AdvancedCoop;

/// <summary>
/// Lobby heartbeat and permanent unlock progression layer on top of the multiplayer base.
/// This is not enemy/mob sync — combat entities are owned by <c>MobsSynchronization</c>.
/// It deliberately avoids constructing fake heroes/items during HeroInit.
/// </summary>
public sealed class CoopAdvancedHardening :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IOnHeroUpdate
{
    private static readonly object Sync = new();
    // True means an explicit gain. A later snapshot must never downgrade a queued gain.
    private static readonly HashSet<string> PendingPermanentItems = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<User, RuneProgress> ProgressByUser = new();
    private static ILogger? _log;
    private static long _nextLobbyHeartbeatTicks;
    private static long _nextProgressSyncTicks;
    private static long _nextProgressFullResendTicks;
    private static long _nextHudStatusTicks;
    private static string _lastSentProgress = string.Empty;
    private static string _lastAppliedProgress = string.Empty;
    private static int _lastKnownRemoteCount = -1;
    private static bool _wasConnected;
    private static NetNode? _hudSessionNet;
    private static bool _connectedHudMessageShown;

    private const double LobbyHeartbeatSeconds = 0.50;
    private const double ProgressSyncSeconds = 1.50;
    private const double ProgressFullResendSeconds = 10.0;
    private const double HudStatusSeconds = 3.00;
    private const int MaxPermanentProgressItems = 4096;
    private const int MaxPermanentItemIdChars = 128;

    public CoopAdvancedHardening(ModEntry entry)
    {
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        _log = entry.Logger;
        entry.Logger.Information("\x1b[32m[[CoopAdvancedHardening] Initializing advanced co-op hardening...]\x1b[0m ");
    }

    void IOnFrameUpdate.OnFrameUpdate(double dt)
    {
        DlcMaskSync.Tick();
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
        {
            _wasConnected = false;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_nextLobbyHeartbeatTicks == 0 || now >= _nextLobbyHeartbeatTicks)
        {
            _nextLobbyHeartbeatTicks = now + SecondsToTicks(LobbyHeartbeatSeconds);
            SendLobbyHeartbeat(net);
            LobbySession.RefreshRoomStatusMenuIfVisible();
        }

        if (_nextProgressSyncTicks == 0 || now >= _nextProgressSyncTicks)
        {
            _nextProgressSyncTicks = now + SecondsToTicks(ProgressSyncSeconds);
            // Before anything is compared or reported: unlocks recorded in an earlier session are
            // part of this save, not something gained now.
            RestoreUnlockRecord(net);
            ReportLocalProgressGains(net);
            ApplyPendingPermanentProgress();
            SendPermanentProgress(net);
        }

        if (_nextHudStatusTicks == 0 || now >= _nextHudStatusTicks)
        {
            _nextHudStatusTicks = now + SecondsToTicks(HudStatusSeconds);
            PushConnectionHudStatus(net);
        }
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        if (LobbySession.NetRef is not { IsAlive: true } net)
            return;
        // Take the baseline before the first pickup, even if the next heartbeat is far away.
        if (LiveUser() is { } user && !ReferenceEquals(user, _baselineUser))
        {
            RestoreUnlockRecord(net);
            ReportLocalProgressGains(net);
        }
        ApplyPendingPermanentProgress();
    }

    private static long SecondsToTicks(double seconds) => (long)(Stopwatch.Frequency * seconds);

    private static void SendLobbyHeartbeat(NetNode net)
    {
        try
        {
            var level = ModEntry.me?._level?.map?.id?.ToString() ?? ModEntry.Instance?.levelId ?? string.Empty;
            var seed = LobbySession.TryGetKnownSeed(out var knownSeed) ? knownSeed : 0;
            net.SendLobbyState(LobbySession.Username, level, seed, GetLocalPermanentProgressSignature());
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Lobby heartbeat failed: {Message}", ex.Message);
        }
    }

    internal static void PrimeHostProgressSnapshot(NetNode? net)
    {
        if (net == null || !net.IsHost)
            return;

        try
        {
            var payload = BuildLocalPermanentProgressPayload();
            _lastSentProgress = payload;
            if (string.IsNullOrWhiteSpace(payload))
                return;

            // This may run before any friend is fully connected. NetNode caches the payload even
            // with zero peers so TCP and Steam initial-state replay can deliver host progression
            // before GEN/RUNCOMMIT and before the client's first procedural generation.
            _nextProgressFullResendTicks = Stopwatch.GetTimestamp() + SecondsToTicks(ProgressFullResendSeconds);
            net.SendRuneProgress(payload);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Initial host progress snapshot failed: {Message}", ex.Message);
        }
    }

    private static void SendPermanentProgress(NetNode net)
    {
        if (net == null || !net.IsHost)
            return;

        try
        {
            // Re-send the pre-launch world snapshot only. Sending a fresh list
            // after a pickup would silently unlock the other player's rune.
            var payload = _lastSentProgress;
            if (string.IsNullOrWhiteSpace(payload) || Stopwatch.GetTimestamp() < _nextProgressFullResendTicks)
                return;
            _nextProgressFullResendTicks = Stopwatch.GetTimestamp() + SecondsToTicks(ProgressFullResendSeconds);
            net.SendRuneProgress(payload);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Progress sync send failed: {Message}", ex.Message);
        }
    }

    private static User? _baselineUser;
    private const int MaxProgressGainsPerReport = 16;

    private static void ReportLocalProgressGains(NetNode net)
    {
        try
        {
            var user = LiveUser();
            if (user?.itemMeta?.permanentItems == null || (!net.IsHost && net.id <= 0))
                return;

            var progress = ProgressByUser.GetOrCreateValue(user);
            // Journal every permanent unlock the local save gained (flasks, money/recycling
            // upgrades, shop rerolls, backpacks, blueprints, runes, ...), not only mobility
            // runes: cells spent on any of them are lost for a client when the host's world
            // is torn down after a wipe, because a connected client never writes its own
            // MSave. The rune whitelist stays only on the host->client RUNEPROG borrow path.
            var permanentGains = progress.ObserveLocal(
                GetAllLocalPermanentItemIds(user), MaxProgressGainsPerReport);
            // The Collector's invest progress (new blueprint found, cells invested, unlocked)
            // lives in itemProgress and is just as easy to lose for a non-host player.
            var itemProgressGains = progress.ObserveLocalProgress(
                GetLocalItemProgressSnapshot(user), MaxProgressGainsPerReport);
            _baselineUser = user;
            var permanentCount = permanentGains?.Count ?? 0;
            var progressCount = itemProgressGains?.Count ?? 0;
            if (permanentCount == 0 && progressCount == 0)
                return;

            // An immediate quit can precede the host's next world save. Journal
            // earned pickups on both sides, never the borrowed RUNEPROG snapshot.
            WriteUnlockRecord(permanentGains, itemProgressGains);
            _log?.Information(
                "[CoopAdvanced] Recorded {Count} local unlock(s) and {ProgressCount} collector progress change(s) earned this session",
                permanentCount,
                progressCount);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Reporting session unlocks failed: {Message}", ex.Message);
        }
    }

    // Earned co-op rewards survive in the selected slot even before the next world save.
    // Legacy records have no provenance. Preserve them rather than deleting real pickups.
    private static User? _unlockRecordRestoredUser;
    private static readonly object UnlockRecordSync = new();

    /// <summary>Everything the local player earned during co-op that still has to reach their save.</summary>
    private sealed class UnlockRecord
    {
        public HashSet<string> PermanentItems { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ItemProgressSnapshot> ItemProgress { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsEmpty => PermanentItems.Count == 0 && ItemProgress.Count == 0;
    }

    private static string GetUnlockRecordPath(int slot) =>
        LobbySession.GetAbsoluteSavePath(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{LobbySession.MultiplayerSaveFolderName}/coop_unlocks_{slot}.json"));

    private static void AddPermanentRecordId(UnlockRecord record, string raw)
    {
        if (record.PermanentItems.Count >= MaxPermanentProgressItems)
            return;
        var id = SanitizePermanentItemId(raw ?? string.Empty);
        if (id.Length > 0)
            record.PermanentItems.Add(id);
    }

    private static void MergeItemProgressRecord(UnlockRecord record, string rawId, int investedCells, bool unlocked)
    {
        var id = SanitizePermanentItemId(rawId ?? string.Empty);
        if (id.Length == 0)
            return;
        var incoming = new ItemProgressSnapshot(id, System.Math.Max(0, investedCells), unlocked);
        if (record.ItemProgress.TryGetValue(id, out var existing))
        {
            record.ItemProgress[id] = new ItemProgressSnapshot(
                id,
                System.Math.Max(existing.InvestedCells, incoming.InvestedCells),
                existing.Unlocked || incoming.Unlocked);
            return;
        }
        if (record.ItemProgress.Count < MaxPermanentProgressItems)
            record.ItemProgress[id] = incoming;
    }

    private static UnlockRecord ReadUnlockRecord(int slot)
    {
        var record = new UnlockRecord();
        try
        {
            var path = GetUnlockRecordPath(slot);
            if (!System.IO.File.Exists(path))
                return record;

            var text = System.IO.File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
                return record;

            using var doc = System.Text.Json.JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                // Legacy format: a bare string array of permanent item ids.
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == System.Text.Json.JsonValueKind.String)
                        AddPermanentRecordId(record, element.GetString() ?? string.Empty);
                }
                return record;
            }

            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return record;

            if (doc.RootElement.TryGetProperty("permanentItems", out var items) &&
                items.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var element in items.EnumerateArray())
                {
                    if (element.ValueKind == System.Text.Json.JsonValueKind.String)
                        AddPermanentRecordId(record, element.GetString() ?? string.Empty);
                }
            }

            if (doc.RootElement.TryGetProperty("itemProgress", out var progress) &&
                progress.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var element in progress.EnumerateArray())
                {
                    if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
                        continue;
                    var id = element.TryGetProperty("itemId", out var idElement) &&
                             idElement.ValueKind == System.Text.Json.JsonValueKind.String
                        ? idElement.GetString() ?? string.Empty
                        : string.Empty;
                    var cells = 0;
                    if (element.TryGetProperty("investedCells", out var cellsElement) &&
                        cellsElement.TryGetInt32(out var parsedCells))
                        cells = parsedCells;
                    var unlocked = element.TryGetProperty("unlocked", out var unlockedElement) &&
                                   unlockedElement.ValueKind == System.Text.Json.JsonValueKind.True;
                    MergeItemProgressRecord(record, id, cells, unlocked);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Unlock record for slot {Slot} could not be read: {Message}", slot, ex.Message);
        }

        return record;
    }

    private static void WriteUnlockRecord(IEnumerable<string>? permanentGains, IEnumerable<ItemProgressSnapshot>? progressGains)
    {
        try
        {
            if ((permanentGains == null && progressGains == null) || !LobbySession.ShouldUseMultiplayerSaveStore())
                return;

            var slot = LobbySession.ResolveSaveSlotNumber(null);
            lock (UnlockRecordSync)
            {
                var record = ReadUnlockRecord(slot);
                var changed = false;
                if (permanentGains != null)
                {
                    foreach (var raw in permanentGains)
                    {
                        var id = SanitizePermanentItemId(raw ?? string.Empty);
                        if (id.Length == 0 || record.PermanentItems.Count >= MaxPermanentProgressItems)
                            continue;
                        changed |= record.PermanentItems.Add(id);
                    }
                }

                if (progressGains != null)
                {
                    foreach (var gain in progressGains)
                    {
                        var id = SanitizePermanentItemId(gain.ItemId ?? string.Empty);
                        if (id.Length == 0)
                            continue;
                        var incoming = new ItemProgressSnapshot(
                            id,
                            System.Math.Max(0, gain.InvestedCells),
                            gain.Unlocked);
                        if (record.ItemProgress.TryGetValue(id, out var existing))
                        {
                            var merged = new ItemProgressSnapshot(
                                id,
                                System.Math.Max(existing.InvestedCells, incoming.InvestedCells),
                                existing.Unlocked || incoming.Unlocked);
                            if (merged != existing)
                            {
                                record.ItemProgress[id] = merged;
                                changed = true;
                            }
                        }
                        else if (record.ItemProgress.Count < MaxPermanentProgressItems)
                        {
                            record.ItemProgress[id] = incoming;
                            changed = true;
                        }
                    }
                }

                if (!changed)
                    return;

                LobbySession.EnsureMultiplayerSaveFolderExists();
                var path = GetUnlockRecordPath(slot);
                var temp = path + ".tmp";
                var payload = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["version"] = 2,
                    ["permanentItems"] = record.PermanentItems
                        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    ["itemProgress"] = record.ItemProgress.Values
                        .OrderBy(x => x.ItemId, StringComparer.OrdinalIgnoreCase)
                        .Select(x => new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["itemId"] = x.ItemId,
                            ["investedCells"] = x.InvestedCells,
                            ["unlocked"] = x.Unlocked
                        })
                        .ToArray()
                };
                System.IO.File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(payload));
                System.IO.File.Move(temp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Unlock record could not be written: {Message}", ex.Message);
        }
    }

    internal static void DeleteUnlockRecord(int slot)
    {
        try
        {
            lock (UnlockRecordSync)
            {
                var path = GetUnlockRecordPath(slot);
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Unlock record for slot {Slot} could not be deleted: {Message}", slot, ex.Message);
        }
    }

    /// <summary>
    /// Puts recorded unlocks back into the save being played, once per loaded save. Runs for the
    /// host role too: a player who earned a rune as a guest and hosts next time still has it only
    /// in the record until that first hosted session saves.
    /// </summary>
    private static void RestoreUnlockRecord(NetNode net)
    {
        try
        {
            if (net == null || !LobbySession.ShouldUseMultiplayerSaveStore())
                return;

            // Same readiness rule as the gain baseline: a live hero means the save has loaded.
            var user = LiveUser();
            if (user == null || ReferenceEquals(_unlockRecordRestoredUser, user))
                return;

            _unlockRecordRestoredUser = user;
            UnlockRecord record;
            lock (UnlockRecordSync)
                record = ReadUnlockRecord(LobbySession.ResolveSaveSlotNumber(null));
            if (record.IsEmpty)
                return;

            var meta = user.itemMeta ?? new ItemMetaManager(user);
            meta.itemProgress ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            meta.permanentItems ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            user.itemMeta = meta;

            var progress = ProgressByUser.GetOrCreateValue(user);
            var restored = 0;
            foreach (var id in record.PermanentItems)
            {
                // A replay may have temporarily granted this ID before the record loaded.
                progress.RestoreLocal(id);
                var hx = id.AsHaxeString();
                if (!meta.hasPermanentItem(hx) && meta.addPermanentItem(hx))
                    restored++;
                EnsureEarnedRuneInInventory(id);
            }

            foreach (var snap in record.ItemProgress.Values)
            {
                if (RestoreItemProgress(meta, snap))
                    restored++;
                progress.RestoreLocalProgress(snap);
                if (snap.Unlocked)
                    EnsureEarnedRuneInInventory(snap.ItemId);
            }

            if (restored > 0)
                _log?.Information("[CoopAdvanced] Restored {Count} unlock(s) recorded in earlier co-op sessions", restored);
        }
        catch (Exception ex)
        {
            // Retry on a later tick rather than marking a half-applied save as done.
            _unlockRecordRestoredUser = null;
            _log?.Warning("[CoopAdvanced] Restoring the unlock record failed: {Message}", ex.Message);
        }
    }

    private static void PushConnectionHudStatus(NetNode net)
    {
        try
        {
            if (!ReferenceEquals(_hudSessionNet, net))
            {
                _hudSessionNet = net;
                _connectedHudMessageShown = false;
                _lastKnownRemoteCount = -1;
                _wasConnected = false;
            }

            var connected = net.HasRemote;
            var remoteCount = net.IsHost ? NetNode.ConnectedClientCount : (connected ? 1 : 0);
            if (connected == _wasConnected && remoteCount == _lastKnownRemoteCount)
                return;

            var previousRemoteCount = _lastKnownRemoteCount;
            _wasConnected = connected;
            _lastKnownRemoteCount = remoteCount;
            if (connected)
            {
                // HasRemote can briefly flap while changing levels or while Steam renegotiates its
                // P2P route. Treat the notification as session state, not a heartbeat, so chat is
                // never flooded with repeated "connected" messages during an otherwise healthy run.
                if (!_connectedHudMessageShown || (net.IsHost && remoteCount > System.Math.Max(0, previousRemoteCount)))
                {
                    var status = net.IsHost
                        ? string.Format(CultureInfo.CurrentCulture, LobbySession.Localize("Co-op: {0} friend(s) connected"), remoteCount)
                        : LobbySession.Localize("Co-op: connected to host");
                    MultiplayerUI.PushSystemMessage(status, 4.0, 1.0);
                    _connectedHudMessageShown = true;
                }
            }
        }
        catch
        {
        }
    }

    public static void ReceiveLobbyState(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return;

        // Live-room heartbeat only. Username updates are applied when the value actually changes
        // (ReceiveRemoteUsername is change-gated) so this path must not spam logs/UI refreshes.
        try
        {
            var parts = payload.Split('|');
            var nameIndex = parts.Length >= 2 ? 1 : 0;
            if (parts.Length > nameIndex && !string.IsNullOrWhiteSpace(parts[nameIndex]))
            {
                var name = parts[nameIndex].Trim();
                if (name.Length > 64)
                    name = name[..64];
                LobbySession.ReceiveRemoteUsername(name);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Lobby state parse failed: {Message}", ex.Message);
        }
    }

    internal static void ReceiveRuneProgress(NetNode source, string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return;

        lock (Sync)
        {
            if (!ReferenceEquals(source, LobbySession.NetRef) || !source.IsAlive)
                return;
            var processed = 0;
            foreach (var raw in payload.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (processed++ >= MaxPermanentProgressItems || PendingPermanentItems.Count >= MaxPermanentProgressItems)
                    break;

                var id = SanitizePermanentItemId(raw);
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (!IsProgressPermanentItem(id))
                    continue;
                PendingPermanentItems.Add(id);
            }
        }

        // Initial-state replay deliberately sends RUNEPROG before GEN/RUNCOMMIT. Apply that
        // snapshot on the game thread immediately instead of waiting for the 1.5s heartbeat: on a
        // fresh/different save the client's first LevelGen can otherwise start before the host's
        // mobility/rune state is visible, recreating the old "same seed but only same save works"
        // race. The coalesced action is also safe when no User exists yet; the normal frame/hero
        // retry keeps the pending items until one becomes available.
        MainThreadPump.EnqueueCriticalMainThreadCoalesced(
            "coop:apply-host-progress",
            ApplyPendingPermanentProgress);
    }

    // Permanent progression unlocks the route on future runs. Native interactions
    // such as VineLadder also check the current hero's actual Meta item.
    private static void EnsureEarnedRuneInInventory(string id)
    {
        if (id is not ("LadderKey" or "TeleportKey")) return;
        try
        {
            var inv = ModEntry.me?.inventory;
            if (inv?.items == null) return;
            for (var i = 0; i < inv.items.length; i++)
                if (inv.items.getDyn(i) is InventItem item && item.kind is InventItemKind.Meta key &&
                    string.Equals(key.Param0?.ToString(), id, StringComparison.Ordinal))
                    return;
            inv.add(new InventItem(new InventItemKind.Meta(id.AsHaxeString())));
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "[CoopAdvanced] Could not equip earned rune {Id}", id);
        }
    }

    private static void ApplyPendingPermanentProgress()
    {
        if (LobbySession.NetRef is not { IsAlive: true } net)
            return;

        string[] pending;
        User? user;
        lock (Sync)
        {
            if (PendingPermanentItems.Count == 0)
                return;
            user = GetUser();
            if (user == null)
                return;
            pending = PendingPermanentItems.ToArray();
            PendingPermanentItems.Clear();
        }

        try
        {
            var meta = user.itemMeta ?? new ItemMetaManager(user);
            meta.itemProgress ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            meta.permanentItems ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            user.itemMeta = meta;

            var progress = ProgressByUser.GetOrCreateValue(user);
            var added = 0;
            foreach (var id in pending)
            {
                var hx = id.AsHaxeString();
                var isNew = !meta.hasPermanentItem(hx) && meta.addPermanentItem(hx);
                progress.ObserveSnapshot(id, isNew);
                if (isNew) added++;
            }

            if (added > 0)
            {
                var sig = string.Join(",", pending.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                if (!string.Equals(sig, _lastAppliedProgress, StringComparison.Ordinal))
                {
                    _lastAppliedProgress = sig;
                    MultiplayerUI.PushSystemMessage(
                        string.Format(CultureInfo.CurrentCulture, LobbySession.Localize("Co-op progression synced: +{0} unlock(s)"), added),
                        6.0,
                        1.5);
                    _log?.Information("[CoopAdvanced] Applied {Count} synced permanent unlocks", added);
                }
            }
        }
        catch (Exception ex)
        {
            // Hashlink objects can be temporarily unavailable during a transition. Requeue instead
            // of losing progression permanently; the next Hero/Frame update will retry.
            lock (Sync)
            {
                if (ReferenceEquals(net, LobbySession.NetRef))
                    foreach (var id in pending)
                        PendingPermanentItems.Add(id);
            }
            _log?.Warning("[CoopAdvanced] Applying permanent progress failed: {Message}", ex.Message);
        }
    }

    private static string BuildLocalPermanentProgressPayload()
    {
        var ids = GetLocalPermanentProgressIds();
        return ids.Count == 0 ? string.Empty : string.Join(",", ids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Puts one journaled Collector entry back into the local ItemMetaManager.</summary>
    private static bool RestoreItemProgress(ItemMetaManager meta, ItemProgressSnapshot snap)
    {
        var changed = false;
        var hx = snap.ItemId.AsHaxeString();

        // An unlocked blueprint is normally present in permanentItems as well. Use the native
        // unlock entry point when available so every side table the game keeps stays in sync.
        if (snap.Unlocked)
        {
            var owned = false;
            try { owned = meta.hasPermanentItem(hx); } catch { }
            if (!owned)
            {
                try { owned = meta.unlockItem(hx); } catch { owned = false; }
                if (!owned)
                {
                    try { owned = meta.addPermanentItem(hx); } catch { owned = false; }
                }
                changed |= owned;
            }
        }

        var arr = meta.itemProgress;
        ItemProgress? entry = null;
        if (arr != null)
        {
            for (int i = 0; i < arr.length; i++)
            {
                if (arr.getDyn(i) is ItemProgress candidate &&
                    string.Equals(candidate.itemId?.ToString(), snap.ItemId, StringComparison.OrdinalIgnoreCase))
                {
                    entry = candidate;
                    break;
                }
            }
        }

        if (entry == null)
        {
            if (snap.InvestedCells <= 0 && !snap.Unlocked)
                return changed;
            try
            {
                entry = new ItemProgress(hx);
                entry.investedCells = System.Math.Max(0, snap.InvestedCells);
                entry.unlocked = snap.Unlocked;
                entry.isNew = snap.Unlocked;
                if (arr == null)
                {
                    arr = (ArrayObj)ArrayUtils.CreateDyn().array;
                    meta.itemProgress = arr;
                }
                arr.push(entry);
                changed = true;
            }
            catch (Exception ex)
            {
                _log?.Warning("[CoopAdvanced] Could not recreate collector progress for {Id}: {Message}", snap.ItemId, ex.Message);
            }
            return changed;
        }

        try
        {
            if (snap.Unlocked && !entry.unlocked)
            {
                entry.unlocked = true;
                entry.isNew = true;
                changed = true;
            }
            if (snap.InvestedCells > entry.investedCells)
            {
                entry.investedCells = System.Math.Max(0, snap.InvestedCells);
                changed = true;
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Could not update collector progress for {Id}: {Message}", snap.ItemId, ex.Message);
        }

        return changed;
    }

    /// <summary>Every permanent unlock currently on the local save, without the rune whitelist.</summary>
    private static List<string> GetAllLocalPermanentItemIds(User user)
    {
        var result = new List<string>();
        var arr = user?.itemMeta?.permanentItems;
        if (arr == null)
            return result;

        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < arr.length; i++)
            {
                var id = SanitizePermanentItemId(arr.getDyn(i)?.ToString() ?? string.Empty);
                if (id.Length == 0 || !seen.Add(id))
                    continue;
                result.Add(id);
                if (result.Count >= MaxPermanentProgressItems)
                    break;
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>Snapshot of the local save's Collector item progress, keyed by item id.</summary>
    private static Dictionary<string, ItemProgressSnapshot> GetLocalItemProgressSnapshot(User user)
    {
        var result = new Dictionary<string, ItemProgressSnapshot>(StringComparer.OrdinalIgnoreCase);
        var arr = user?.itemMeta?.itemProgress;
        if (arr == null)
            return result;

        try
        {
            for (int i = 0; i < arr.length; i++)
            {
                if (result.Count >= MaxPermanentProgressItems)
                    break;
                if (arr.getDyn(i) is not ItemProgress entry)
                    continue;
                var id = SanitizePermanentItemId(entry.itemId?.ToString() ?? string.Empty);
                if (id.Length == 0)
                    continue;

                int cells;
                bool unlocked;
                try { cells = System.Math.Max(0, entry.investedCells); } catch { cells = 0; }
                try { unlocked = entry.unlocked; } catch { unlocked = false; }

                if (result.TryGetValue(id, out var existing))
                {
                    result[id] = new ItemProgressSnapshot(
                        id,
                        System.Math.Max(existing.InvestedCells, cells),
                        existing.Unlocked || unlocked);
                }
                else
                {
                    result[id] = new ItemProgressSnapshot(id, cells, unlocked);
                }
            }
        }
        catch
        {
        }

        return result;
    }

    private static string GetLocalPermanentProgressSignature()
    {
        var ids = GetLocalPermanentProgressIds();
        return ids.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static List<string> GetLocalPermanentProgressIds()
    {
        var result = new List<string>();
        var user = GetUser();
        var arr = user?.itemMeta?.permanentItems;
        if (arr == null)
            return result;

        try
        {
            for (int i = 0; i < arr.length; i++)
            {
                var id = SanitizePermanentItemId(arr.getDyn(i)?.ToString() ?? string.Empty);
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (!IsProgressPermanentItem(id))
                    continue;
                if (!result.Any(existing => string.Equals(existing, id, StringComparison.OrdinalIgnoreCase)))
                    result.Add(id);
            }
        }
        catch
        {
        }

        return result;
    }

    // A client can stay in the same game after disconnect. Remove only IDs that
    // this session actually injected. Keep failed cleanups tagged for the save guard.
    internal static bool TryReleaseBorrowedRunes(User user, bool endSession = false)
    {
        if (user == null || !ProgressByUser.TryGetValue(user, out var progress))
            return true;
        try
        {
            if (!endSession && !progress.HasBorrowed)
                return true;
            if (progress.HasBorrowed && user.itemMeta?.permanentItems is { } items)
            {
                for (int i = items.length - 1; i >= 0; i--)
                {
                    var item = items.getDyn(i);
                    if (item?.ToString() is string id && progress.IsBorrowed(id) && !items.remove(item))
                        return false;
                }
            }
            ProgressByUser.Remove(user);
            return true;
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Could not remove temporary unlocks: {Message}", ex.Message);
            return false;
        }
    }

    internal static void ResetSessionState()
    {
        lock (Sync)
        {
            PendingPermanentItems.Clear();
            _lastSentProgress = string.Empty;
            _lastAppliedProgress = string.Empty;
        }

        foreach (var (user, _) in ProgressByUser)
            TryReleaseBorrowedRunes(user, endSession: true);
        _baselineUser = null;
        _unlockRecordRestoredUser = null;

        _nextLobbyHeartbeatTicks = 0;
        _nextProgressSyncTicks = 0;
        _nextProgressFullResendTicks = 0;
        _nextHudStatusTicks = 0;
        _lastKnownRemoteCount = -1;
        _wasConnected = false;
        _hudSessionNet = null;
        _connectedHudMessageShown = false;
    }

    // On a host disconnect the menu can keep a reference to the destroyed hero
    // and its foreign save until another hero spawns.
    internal static User? LiveUser()
    {
        try { return ModEntry.me is { destroyed: false } hero ? hero._level?.game?.user : null; }
        catch { return null; }
    }

    private static User? GetUser()
    {
        if (LiveUser() is { } live) return live;
        try { if (ModEntry.me is { destroyed: true }) return dc.Main.Class.ME?.user; }
        catch { return null; }
        try { if (ModEntry.Instance?.game?.user != null) return ModEntry.Instance.game.user; } catch { }
        try { if (dc.pr.Game.Class.ME?.user != null) return dc.pr.Game.Class.ME.user; } catch { }
        try { if (dc.Main.Class.ME?.user != null) return dc.Main.Class.ME.user; } catch { }
        return null;
    }

    private static string SanitizePermanentItemId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return string.Empty;
        var safe = id.Trim().Replace("|", "/").Replace(",", ";").Replace("\r", string.Empty).Replace("\n", string.Empty);
        return safe.Length <= MaxPermanentItemIdChars ? safe : safe[..MaxPermanentItemIdChars];
    }

    /// <summary>
    /// Filter for the host -> client RUNEPROG borrow snapshot only: shared mobility runes that
    /// unlock the route in the host's world. It must NOT be used for the local unlock journal;
    /// everything the local save earns is journaled there (<see cref="GetAllLocalPermanentItemIds"/>).
    /// </summary>
    private static bool IsProgressPermanentItem(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        // Mobility/rune/progression unlocks. Kept broad because Dead Cells internal IDs vary by version/DLC.
        var lower = id.ToLowerInvariant();
        return lower.Contains("rune") ||
               lower.Contains("key") ||
               lower.Contains("teleport") ||
               lower.Contains("spider") ||
               lower.Contains("belier") ||
               lower.Contains("ram") ||
               lower.Contains("gardener") ||
               lower.Contains("vine") ||
               lower.Contains("wall") ||
               lower.Contains("challenger") ||
               lower.Contains("homunculus") ||
               lower.Contains("explokey") ||
               lower.Contains("pokebomb") ||
               lower.Contains("mirror") ||
               lower.Contains("backpack") ||
               lower.Contains("armory") ||
               lower.Contains("recycling") ||
               lower.Contains("shopcategor");
    }
}
