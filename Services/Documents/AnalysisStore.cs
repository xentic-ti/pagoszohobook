using Microsoft.Extensions.Caching.Memory;
using Spagoszohobook.Models.Documents;

namespace Spagoszohobook.Services.Documents;

/// <summary>
/// Estado TEMPORAL en memoria, aislado por usuario: carpeta seleccionada, última ejecución y registro de versiones
/// ya procesadas. No sobrevive a un reinicio, no se escribe a disco y NO es un historial permanente.
/// </summary>
public interface IAnalysisStore
{
    SelectedFolderRef? GetSelection(string userKey);
    void SetSelection(string userKey, SelectedFolderRef folder);
    AnalysisRun? GetRun(string userKey);
    void SetRun(string userKey, AnalysisRun run);
    ProcessedDocument? FindReusable(string userKey, FileVersion version);
    ProcessedDocument? FindByHash(string userKey, string hash);
    void Remember(string userKey, ProcessedDocument document);
}

public sealed class InMemoryAnalysisStore(IMemoryCache cache) : IAnalysisStore
{
    private static readonly MemoryCacheEntryOptions Lifetime = new() { SlidingExpiration = TimeSpan.FromMinutes(60) };

    private sealed class UserState
    {
        public readonly object Gate = new();
        public SelectedFolderRef? Selection;
        public AnalysisRun? Run;
        public readonly Dictionary<(string Drive, string Item), ProcessedDocument> Registry = [];
    }

    // Una clave por usuario: un usuario nunca puede leer el estado de otro.
    private UserState State(string userKey) =>
        cache.GetOrCreate("analysis:" + userKey, e => { e.SetOptions(Lifetime); return new UserState(); })!;

    public SelectedFolderRef? GetSelection(string userKey) { var s = State(userKey); lock (s.Gate) return s.Selection; }
    public void SetSelection(string userKey, SelectedFolderRef folder) { var s = State(userKey); lock (s.Gate) s.Selection = folder; }
    public AnalysisRun? GetRun(string userKey) { var s = State(userKey); lock (s.Gate) return s.Run; }
    public void SetRun(string userKey, AnalysisRun run) { var s = State(userKey); lock (s.Gate) s.Run = run; }

    public ProcessedDocument? FindReusable(string userKey, FileVersion v)
    {
        var s = State(userKey);
        lock (s.Gate)
        {
            if (!s.Registry.TryGetValue((v.DriveId, v.ItemId), out var prev)) return null;
            return SameVersion(prev.File, v) ? prev : null;
        }
    }

    public ProcessedDocument? FindByHash(string userKey, string hash)
    {
        var s = State(userKey);
        lock (s.Gate) return s.Registry.Values.FirstOrDefault(d => d.ContentHash == hash && d.Status is DocumentProcessingStatus.Processed or DocumentProcessingStatus.NeedsReview);
    }

    public void Remember(string userKey, ProcessedDocument document)
    {
        var s = State(userKey);
        lock (s.Gate) s.Registry[(document.File.DriveId, document.File.ItemId)] = document with { Match = null };
    }

    private static bool SameVersion(FileVersion a, FileVersion b) =>
        a.ETag is not null && b.ETag is not null ? a.ETag == b.ETag
        : a.CTag is not null && b.CTag is not null ? a.CTag == b.CTag
        : a.ModifiedAt is not null && a.ModifiedAt == b.ModifiedAt && a.Size == b.Size;
}
