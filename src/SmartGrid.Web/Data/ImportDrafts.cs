using System.Collections.Concurrent;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>
/// Rows read from a CIM file, kept for a while so that the person who read them can take them as a workbook and add what is missing.
/// Nothing is stored: a restart or half an hour only means that the file has to be read again.
/// </summary>
public sealed class ImportDrafts(TimeProvider time)
{
    private const int Limit = 4;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private sealed record Draft(string User, NetworkFile File, DateTimeOffset At);
    private readonly ConcurrentDictionary<Guid, Draft> _drafts = [];

    public Guid Add(string user, NetworkFile file)
    {
        var now = time.GetUtcNow();
        // A new file replaces the previous one of the same person, and a large network takes a lot of memory.
        foreach (var (key, _) in _drafts.Where(d => d.Value.User == user || now - d.Value.At > Lifetime).Concat(_drafts.OrderByDescending(d => d.Value.At).Skip(Limit - 1)).ToList())
            _drafts.TryRemove(key, out _);
        var id = Guid.NewGuid();
        _drafts[id] = new(user, file, now);
        return id;
    }

    public NetworkFile? Find(Guid id, string? user) =>
        _drafts.TryGetValue(id, out var d) && d.User == user && time.GetUtcNow() - d.At <= Lifetime ? d.File : null;
}
