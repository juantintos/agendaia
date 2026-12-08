using System.Collections.Concurrent;

namespace AgendaIA.Dev;

public record ToolTrace(long Seq, string Tool, string Input, string Output, DateTime Utc);

/// <summary>Solo en modo desarrollo: guarda en memoria las últimas tools ejecutadas por conversación para el chat de prueba.</summary>
public class DevTrace
{
    private long _seq;
    private readonly ConcurrentDictionary<long, ConcurrentQueue<ToolTrace>> _byConv = new();

    public void Add(long conversacionId, string tool, string input, string output)
    {
        var q = _byConv.GetOrAdd(conversacionId, _ => new());
        q.Enqueue(new ToolTrace(Interlocked.Increment(ref _seq), tool, input, output, DateTime.UtcNow));
        while (q.Count > 200 && q.TryDequeue(out _)) { }
    }

    public IEnumerable<ToolTrace> Since(long conversacionId, long seq) =>
        _byConv.TryGetValue(conversacionId, out var q) ? q.Where(t => t.Seq > seq) : [];
}
