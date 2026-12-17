using System.Collections.Concurrent;

namespace SmartGrid.Web.Data;

/// <summary>
/// What was read from somebody's files, kept for a while so that the same person can download it: rows of a CIM file as a workbook
/// to be completed, or a report about the data. Nothing is stored: after a restart or half an hour the files have to be read again.
/// </summary>
public sealed class Drafts<T>(TimeProvider time) where T : class
{
    private const int Limit = 4;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private sealed record Draft(string User, T Content, DateTimeOffset At);
    private readonly ConcurrentDictionary<Guid, Draft> _drafts = [];

    public Guid Add(string user, T content)
    {
        var now = time.GetUtcNow();
        // A new one replaces the previous one of the same person, and a large network takes a lot of memory.
        foreach (var (key, _) in _drafts.Where(d => d.Value.User == user || now - d.Value.At > Lifetime).Concat(_drafts.OrderByDescending(d => d.Value.At).Skip(Limit - 1)).ToList())
            _drafts.TryRemove(key, out _);
        var id = Guid.NewGuid();
        _drafts[id] = new(user, content, now);
        return id;
    }

    public T? Find(Guid id, string? user) =>
        _drafts.TryGetValue(id, out var d) && d.User == user && time.GetUtcNow() - d.At <= Lifetime ? d.Content : null;
}
