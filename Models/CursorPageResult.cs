namespace Firebase.Models;

/// <summary>Result of a cursor-paginated query using relative previous/next navigation.</summary>
public sealed class CursorPageResult<T>
{
    public List<T> Items { get; init; } = new();
    public string? CursorAnterior { get; init; }
    public string? CursorSiguiente { get; init; }
    public bool HasPrevious { get; init; }
    public bool HasNext { get; init; }
}
