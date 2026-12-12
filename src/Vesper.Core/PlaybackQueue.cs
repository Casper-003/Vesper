using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Vesper.Core;

public sealed record QueueEntry(Guid Id, string SongId, string Title);
public sealed record QueueRemoval(QueueEntry Entry, int OriginalIndex);
public enum PlaybackState { Idle, Loading, Playing, Paused }

public sealed class PlaybackQueue : INotifyPropertyChanged
{
    private const int MaxHistory = 50;

    public event PropertyChangedEventHandler? PropertyChanged;
    private readonly List<QueueEntry> history = [];
    private QueueEntry? current;
    private PlaybackState state;
    public ObservableCollection<QueueEntry> Pending { get; } = [];
    public bool HasPrevious => history.Count > 0;
    public int HistoryCount => history.Count;
    public QueueEntry? Current
    {
        get => current;
        private set
        {
            if (current == value) return;
            current = value;
            PropertyChanged?.Invoke(this, new(nameof(Current)));
        }
    }
    public PlaybackState State
    {
        get => state;
        private set
        {
            if (state == value) return;
            state = value;
            PropertyChanged?.Invoke(this, new(nameof(State)));
        }
    }

    public QueueEntry Add(Song song)
    {
        var entry = new QueueEntry(Guid.NewGuid(), song.Id, song.Title);
        Pending.Add(entry);
        return entry;
    }

    public bool MovePending(Guid entryId, int newIndex)
    {
        int index = FindPending(entryId);
        if (index < 0 || newIndex < 0 || newIndex >= Pending.Count || index == newIndex) return false;
        Pending.Move(index, newIndex);
        return true;
    }

    public bool MovePendingVisible(Guid entryId, IReadOnlyList<Guid> visibleIdsWithoutEntry, int targetVisibleIndex)
    {
        int fromIndex = FindPending(entryId);
        if (fromIndex < 0 || visibleIdsWithoutEntry.Count == 0) return false;

        int clampedVisible = Math.Clamp(targetVisibleIndex, 0, visibleIdsWithoutEntry.Count);
        int targetIndex;
        if (clampedVisible < visibleIdsWithoutEntry.Count)
        {
            int anchorIndex = FindPending(visibleIdsWithoutEntry[clampedVisible]);
            if (anchorIndex < 0) return false;
            targetIndex = fromIndex < anchorIndex ? anchorIndex - 1 : anchorIndex;
        }
        else
        {
            int lastVisibleIndex = FindPending(visibleIdsWithoutEntry[^1]);
            if (lastVisibleIndex < 0) return false;
            targetIndex = fromIndex < lastVisibleIndex ? lastVisibleIndex : lastVisibleIndex + 1;
        }

        targetIndex = Math.Clamp(targetIndex, 0, Pending.Count - 1);
        if (targetIndex == fromIndex) return false;
        Pending.Move(fromIndex, targetIndex);
        return true;
    }

    public bool InsertNext(Guid entryId) => MovePending(entryId, 0);

    public QueueRemoval? RemovePending(Guid entryId)
    {
        int index = FindPending(entryId);
        if (index < 0) return null;
        var removal = new QueueRemoval(Pending[index], index);
        Pending.RemoveAt(index);
        return removal;
    }

    public bool RestorePending(QueueRemoval removal)
    {
        if (Current?.Id == removal.Entry.Id || FindPending(removal.Entry.Id) >= 0) return false;
        Pending.Insert(Math.Clamp(removal.OriginalIndex, 0, Pending.Count), removal.Entry);
        return true;
    }

    private int FindPending(Guid entryId)
    {
        for (int index = 0; index < Pending.Count; index++)
            if (Pending[index].Id == entryId) return index;
        return -1;
    }

    public Song? StartNext(IEnumerable<Song> library, out int skipped, bool preserveUnavailable = false)
    {
        if (Current is { } previous)
        {
            history.Add(previous);
            if (history.Count > MaxHistory) history.RemoveAt(0);
        }
        Current = null;
        State = PlaybackState.Idle;
        skipped = 0;
        var lookup = library.ToDictionary(s => s.Id);
        if (preserveUnavailable)
        {
            for (int i = 0; i < Pending.Count; i++)
            {
                QueueEntry entry = Pending[i];
                if (!lookup.TryGetValue(entry.SongId, out Song? song) || !song.IsAvailable)
                {
                    skipped++;
                    continue;
                }
                Pending.RemoveAt(i);
                Current = entry;
                State = PlaybackState.Loading;
                return song;
            }
            return null;
        }

        while (Pending.Count > 0)
        {
            QueueEntry entry = Pending[0];
            Pending.RemoveAt(0);
            if (!lookup.TryGetValue(entry.SongId, out Song? song) || !song.IsAvailable)
            { skipped++; continue; }
            Current = entry;
            State = PlaybackState.Loading;
            return song;
        }
        return null;
    }

    public Song? StartPendingEntry(Guid entryId, IEnumerable<Song> library)
    {
        int index = FindPending(entryId);
        if (index < 0) return null;
        QueueEntry target = Pending[index];
        var lookup = library.ToDictionary(s => s.Id);
        if (!lookup.TryGetValue(target.SongId, out Song? song) || !song.IsAvailable)
            return null;

        if (Current is { } previous)
        {
            history.Add(previous);
            if (history.Count > MaxHistory) history.RemoveAt(0);
        }

        Pending.RemoveAt(index);
        Current = target;
        State = PlaybackState.Loading;
        return song;
    }

    public Song? StartPrevious(IEnumerable<Song> library, out int skipped)
    {
        skipped = 0;
        if (history.Count == 0) return null;
        var lookup = library.ToDictionary(s => s.Id);
        while (history.Count > 0)
        {
            int index = history.Count - 1;
            QueueEntry entry = history[index];
            history.RemoveAt(index);
            if (!lookup.TryGetValue(entry.SongId, out Song? song) || !song.IsAvailable)
            {
                skipped++;
                continue;
            }
            if (Current is { } activeEntry)
                Pending.Insert(0, activeEntry);
            Current = entry;
            State = PlaybackState.Loading;
            return song;
        }
        return null;
    }

    public void MarkPlaying() { if (Current is not null) State = PlaybackState.Playing; }
    public void MarkPaused() { if (Current is not null) State = PlaybackState.Paused; }

    public void RemapSongIds(IReadOnlyDictionary<string, string> aliases)
    {
        for (int i = 0; i < Pending.Count; i++)
            if (aliases.TryGetValue(Pending[i].SongId, out string? id)) Pending[i] = Pending[i] with { SongId = id };
        for (int i = 0; i < history.Count; i++)
            if (aliases.TryGetValue(history[i].SongId, out string? histId)) history[i] = history[i] with { SongId = histId };
        if (Current is not null && aliases.TryGetValue(Current.SongId, out string? currentId))
            Current = Current with { SongId = currentId };
    }

    public void ExitSession()
    {
        if (Current is not null) Pending.Insert(0, Current);
        history.Clear();
        Current = null;
        State = PlaybackState.Idle;
    }
}
