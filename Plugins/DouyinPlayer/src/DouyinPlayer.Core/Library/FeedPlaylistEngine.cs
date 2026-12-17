namespace DouyinPlayer.Core.Library;

internal sealed class FeedPlaylistEngine
{
    readonly Stack<MediaItem> back = new(), forward = new(), deck = new();
    readonly Dictionary<string, int> indices = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string> favorites = [];
    int weight = 1;
    internal int RoundSize => Items.Count + favorites.Count * (weight - 1);
    bool newSelection = true;
    public IReadOnlyList<MediaItem> Items { get; private set; } = [];
    public MediaItem? Current { get; private set; }
    public PlayMode Mode { get; private set; }

    public void Rebuild(IReadOnlyList<MediaItem> items, PlayMode mode, Func<MediaItem, bool>? isFavorite = null, int favoriteWeight = 2)
    {
        bool same = mode == Mode && items.Count == Items.Count && items.Select(v => v.Key).SequenceEqual(Items.Select(v => v.Key));
        var preferred = mode == PlayMode.Shuffle && isFavorite != null
            ? items.Where(isFavorite).Select(v => v.Key).ToHashSet() : [];
        // A lone favorite needs a different title between its appearances, including across rounds.
        int nextWeight = Math.Clamp(favoriteWeight, 1, 5);
        if (preferred.Count == 1) nextWeight = Math.Min(nextWeight, items.Count - 1);
        if (nextWeight <= 1 || preferred.Count == items.Count) preferred.Clear();
        if (preferred.Count == 0) nextWeight = 1;
        if (weight != nextWeight || !favorites.SetEquals(preferred))
        {
            deck.Clear();
            newSelection = true;
        }
        favorites = preferred;
        weight = nextWeight;
        Items = items;
        Mode = mode;
        if (!same)
        {
            indices.Clear();
            for (int i = 0; i < items.Count; i++) indices[items[i].FilePath] = i;
            back.Clear(); forward.Clear(); deck.Clear();
            newSelection = true;
        }
        if (Current != null && indices.TryGetValue(Current.FilePath, out int index)) Current = items[index];
    }

    public MediaItem Select(MediaItem next)
    {
        if (Current != null && indices.ContainsKey(Current.FilePath) && Current.Key != next.Key) back.Push(Current);
        forward.Clear(); deck.Clear(); newSelection = true;
        return Current = next;
    }

    public MediaItem? Move(int direction)
    {
        if (Items.Count == 0) return null;
        bool previous = direction < 0;
        var history = previous ? back : forward;
        var opposite = previous ? forward : back;
        int index = Current == null ? -1 : indices.GetValueOrDefault(Current.FilePath, -1);
        MediaItem next;
        if (history.TryPop(out var entry)) next = Items[indices[entry.FilePath]];
        else if (Mode == PlayMode.Shuffle)
        {
            if (deck.Count == 0) Refill(index);
            next = Items[indices[deck.Pop().FilePath]];
        }
        else next = Items[index < 0 ? (previous ? Items.Count - 1 : 0) : (index + direction + Items.Count) % Items.Count];
        if (index >= 0 && index != indices[next.FilePath]) opposite.Push(Items[index]);
        return Current = next;
    }

    void Refill(int index)
    {
        var cards = new List<int>(RoundSize);
        var remaining = new int[Items.Count];
        for (int i = 0; i < Items.Count; i++)
        {
            remaining[i] = favorites.Contains(Items[i].Key) ? weight : 1;
            if (newSelection && i == index && Items.Count > 1) remaining[i]--;
            for (int copy = 0; copy < remaining[i]; copy++) cards.Add(i);
        }
        newSelection = false;
        Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cards));
        for (int i = 0; i < cards.Count && Items.Count > 1; i++)
        {
            var previous = i == 0 ? index : cards[i - 1];
            int next = i;
            while (cards[next] == previous) next++;
            // Near the end, a title filling more than half the remaining slots must
            // go next. Otherwise we could finish with several copies of it in a row.
            int left = cards.Count - i;
            if (left < 2 * weight && left % 2 == 1)
            {
                for (int j = i; j < cards.Count; j++)
                    if (remaining[cards[j]] > left / 2) { next = j; break; }
            }
            (cards[i], cards[next]) = (cards[next], cards[i]);
            remaining[cards[i]]--;
        }
        for (int i = cards.Count - 1; i >= 0; i--) deck.Push(Items[cards[i]]);
    }

    public IEnumerable<MediaItem> Nearby()
    {
        if (Current == null || !indices.TryGetValue(Current.FilePath, out int i)) yield break;
        if (Mode == PlayMode.Shuffle)
        {
            foreach (var video in back.Take(2).Concat(deck.Take(3))) yield return video;
        }
        else for (int j = -2; j <= 3; j++) if (i + j >= 0 && i + j < Items.Count) yield return Items[i + j];
    }
}
