using dc;


namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        /// <summary>Assigned id for the listen-server host (<see cref="NetNode"/>).</summary>
        internal const int MultiplayerHostAssignedId = 1;

        internal static bool IsLocalPlayerDowned()
        {
            return Instance != null && Instance._localFakeDead;
        }

        internal static bool ShouldAnchorLocalDownedCorpse()
        {
            return Instance != null && Instance._localFakeDead;
        }

        /// <summary>
        /// True when the session host is fake-dead (on host) or their down state was received (on client).
        /// </summary>
        internal static bool IsSessionHostDowned(NetNode? net)
        {
            if (net == null || !net.IsAlive)
                return false;
            if (net.IsHost)
                return IsLocalPlayerDowned();
            return IsRemotePlayerDowned(MultiplayerHostAssignedId);
        }

        internal static void PrepareDownedExit(Entity target)
        {
            var instance = Instance;
            var hero = me;
            if (instance == null || hero == null || !instance._localFakeDead)
                return;

            // A downed hero cannot walk through the exit: it has locked controls, frozen physics,
            // a permanent corpse position snap in MaintainLocalFakeDeath and _targetable=false, so
            // the native exit activation is refused (or undone next frame). When the teammate has
            // no flask charge left to revive, that left the downed player stuck in the old level
            // forever. Apply the exit penalty first, then clear the whole fake-death state so the
            // native activation runs for a normal, controllable hero standing on the exit.
            instance.ApplyLocalDownedExitPenaltyIfNeededCore();
            instance.ResetFakeDeathState(
                unlockLocalHero: true,
                sendNetworkUpState: true,
                clearRemoteDownedTracking: false,
                clearDownedAnnouncements: false);
            try { hero.cancelVelocities(); } catch { }
            try { hero.setPosCase(target.cx, target.cy, 0.5, 1.0); } catch { }
            try { hero.cancelVelocities(); } catch { }
            // Match a normal revive: never hand the exit a 1 HP survivor.
            try
            {
                var targetLife = System.Math.Max(1, (int)System.Math.Ceiling(hero.maxLife * 0.5));
                if (hero.life < targetLife)
                    hero.life = targetLife;
            }
            catch
            {
            }
        }

        internal static bool IsRemotePlayerDowned(int userId)
        {
            var instance = Instance;
            if (instance == null || userId <= 0)
                return false;

            if (!instance._remoteDowned.TryGetValue(userId, out var state) || state == null)
                return false;

            var localLevelId = instance.GetCurrentLevelId();
            if (!string.IsNullOrEmpty(localLevelId) &&
                !string.IsNullOrEmpty(state.LevelId) &&
                !string.Equals(localLevelId, state.LevelId, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        internal static bool HasAnyPlayerDownedForCombat()
        {
            var instance = Instance;
            if (instance == null)
                return false;

            if (instance._localFakeDead)
                return true;

            if (instance._remoteDowned.Count == 0)
                return false;

            var localLevelId = instance.GetCurrentLevelId();
            foreach (var state in instance._remoteDowned.Values)
            {
                if (state == null)
                    continue;
                if (string.IsNullOrEmpty(localLevelId) ||
                    string.IsNullOrEmpty(state.LevelId) ||
                    string.Equals(localLevelId, state.LevelId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsEntityDownedForCombat(Entity? entity)
        {
            if (entity == null)
                return false;

            var localHero = me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && ReferenceEquals(entity, localHero))
                return IsLocalPlayerDowned();

            var net = _net;
            var localId = net?.id ?? 0;
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client == null || !ReferenceEquals(entity, client))
                    continue;

                var remoteId = clientIds[i];
                if (remoteId <= 0)
                    return false;
                if (localId > 0 && remoteId == localId)
                    return IsLocalPlayerDowned();
                return IsRemotePlayerDowned(remoteId);
            }

            return false;
        }
    }
}
