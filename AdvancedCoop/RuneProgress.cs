namespace DeadCellsMultiplayerMod.AdvancedCoop;

/// <summary>
/// Collector progress state for one item blueprint. Mirrors the fields of <c>dc.tool.ItemProgress</c>
/// that matter for co-op persistence.
/// </summary>
internal readonly record struct ItemProgressSnapshot(string ItemId, int InvestedCells, bool Unlocked);

/// <summary>Tracks the provenance of unlocks on one live user. Never serialized.</summary>
internal sealed class RuneProgress
{
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _borrowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ItemProgressSnapshot> _knownProgress = new(StringComparer.OrdinalIgnoreCase);
    private bool _started;
    private bool _progressStarted;

    internal bool HasBorrowed => _borrowed.Count != 0;
    internal bool IsBorrowed(string id) => _borrowed.Contains(id);

    internal void ObserveSnapshot(string id, bool added)
    {
        _known.Add(id);
        if (added) _borrowed.Add(id);
    }

    internal void RestoreLocal(string id)
    {
        _known.Add(id);
        _borrowed.Remove(id);
    }

    internal void RestoreLocalProgress(ItemProgressSnapshot state)
    {
        _knownProgress[state.ItemId] = state;
        if (state.Unlocked)
        {
            _known.Add(state.ItemId);
            _borrowed.Remove(state.ItemId);
        }
    }

    // Seed only once the actual run has a hero, including after Continue. A snapshot
    // can arrive before that, or repeat after a reward. Neither is a local pickup.
    internal List<string>? ObserveLocal(IEnumerable<string> ids, int limit)
    {
        if (!_started)
        {
            _known.UnionWith(ids);
            _started = true;
            return null;
        }

        List<string>? gains = null;
        foreach (var id in ids)
        {
            if (!_known.Add(id))
                continue;
            // A rune injected from the host's snapshot is a loan, not something earned here.
            if (_borrowed.Contains(id))
                continue;
            (gains ??= new()).Add(id);
            if (gains.Count == limit)
                break;
        }
        return gains;
    }

    /// <summary>
    /// Same idea as <see cref="ObserveLocal"/> for the Collector's per-item invest progress
    /// (<c>ItemMetaManager.itemProgress</c>). Returns entries that appeared or moved forward since
    /// the baseline was seeded: newly found blueprints, cells invested into them and unlocks.
    /// </summary>
    internal List<ItemProgressSnapshot>? ObserveLocalProgress(IReadOnlyDictionary<string, ItemProgressSnapshot> snapshot, int limit)
    {
        if (!_progressStarted)
        {
            _knownProgress.Clear();
            foreach (var pair in snapshot)
                _knownProgress[pair.Key] = pair.Value;
            _progressStarted = true;
            return null;
        }

        List<ItemProgressSnapshot>? gains = null;
        foreach (var pair in snapshot)
        {
            var incoming = pair.Value;
            if (_knownProgress.TryGetValue(pair.Key, out var known))
            {
                var merged = new ItemProgressSnapshot(
                    pair.Key,
                    Math.Max(known.InvestedCells, incoming.InvestedCells),
                    known.Unlocked || incoming.Unlocked);
                if (merged == known)
                    continue;
                _knownProgress[pair.Key] = merged;
                (gains ??= new()).Add(merged);
            }
            else
            {
                _knownProgress[pair.Key] = incoming;
                (gains ??= new()).Add(incoming);
            }

            if (gains.Count == limit)
                break;
        }
        return gains;
    }
}
