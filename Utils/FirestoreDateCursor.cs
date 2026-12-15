using System.Text;
using Firebase.Models;
using Google.Cloud.Firestore;

namespace Firebase.Utils;

/// <summary>Opaque URL-safe cursor for Firestore date+DocumentId keyset pagination and in-memory fallback slicing.</summary>
public sealed class FirestoreDateCursor
{
    public bool IsDate { get; }
    public string Direction { get; }
    public DateTime DateUtc { get; }
    public string DocumentId { get; }
    public int Index { get; }

    private FirestoreDateCursor(bool isDate, string direction, DateTime dateUtc, string documentId, int index)
    {
        IsDate = isDate;
        Direction = direction;
        DateUtc = dateUtc;
        DocumentId = documentId;
        Index = index;
    }

    public static string EncodeDate(string direction, DateTime utcDate, string documentId)
    {
        if (direction is not ("prev" or "next"))
            throw new ArgumentException("Dirección de cursor inválida.", nameof(direction));
        if (string.IsNullOrEmpty(documentId))
            throw new ArgumentException("DocumentId requerido.", nameof(documentId));

        var utc = utcDate.Kind == DateTimeKind.Utc ? utcDate : utcDate.ToUniversalTime();
        var raw = $"d|{direction}|{utc.Ticks}|{documentId}";
        return ToBase64Url(Encoding.UTF8.GetBytes(raw));
    }

    public static string EncodeIndex(string direction, int index)
    {
        if (direction is not ("prev" or "next"))
            throw new ArgumentException("Dirección de cursor inválida.", nameof(direction));
        if (index < 0)
            throw new ArgumentOutOfRangeException(nameof(index));

        return ToBase64Url(Encoding.UTF8.GetBytes($"i|{direction}|{index}"));
    }

    public static bool TryDecode(string? token, out FirestoreDateCursor? cursor, out string? error)
    {
        cursor = null;
        error = null;
        if (string.IsNullOrWhiteSpace(token))
            return true;

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(FromBase64Url(token.Trim()));
        }
        catch (FormatException)
        {
            error = "Formato de cursor inválido.";
            return false;
        }

        if (decoded.StartsWith("d|", StringComparison.Ordinal))
        {
            var parts = decoded.Split('|', 4);
            if (parts.Length != 4
                || parts[1] is not ("prev" or "next")
                || !long.TryParse(parts[2], out var ticks)
                || ticks < DateTime.MinValue.Ticks
                || ticks > DateTime.MaxValue.Ticks
                || string.IsNullOrEmpty(parts[3]))
            {
                error = "Cursor de fecha inválido.";
                return false;
            }

            cursor = new FirestoreDateCursor(true, parts[1], new DateTime(ticks, DateTimeKind.Utc), parts[3], 0);
            return true;
        }

        if (decoded.StartsWith("i|", StringComparison.Ordinal))
        {
            var parts = decoded.Split('|', 3);
            if (parts.Length != 3
                || parts[1] is not ("prev" or "next")
                || !int.TryParse(parts[2], out var index)
                || index < 0)
            {
                error = "Cursor de índice inválido.";
                return false;
            }

            cursor = new FirestoreDateCursor(false, parts[1], default, string.Empty, index);
            return true;
        }

        error = "Tipo de cursor desconocido.";
        return false;
    }

    public static async Task<CursorPageResult<T>> ExecuteFirestorePageAsync<T>(
        Query baseQuery,
        string dateField,
        bool ascending,
        int pageSize,
        FirestoreDateCursor? cursor,
        Func<DocumentSnapshot, DateTime> getDateUtc,
        Func<IReadOnlyList<DocumentSnapshot>, Task<List<T>>> projectDocs)
    {
        pageSize = pageSize > 0 ? pageSize : 20;
        var activeCursor = cursor is { IsDate: true } ? cursor : null;
        bool previous = activeCursor?.Direction == "prev";

        Query query = ascending
            ? baseQuery.OrderBy(dateField).OrderBy(FieldPath.DocumentId)
            : baseQuery.OrderByDescending(dateField).OrderByDescending(FieldPath.DocumentId);

        if (activeCursor != null)
        {
            var utc = DateTime.SpecifyKind(activeCursor.DateUtc, DateTimeKind.Utc);
            query = previous
                ? query.EndBefore(utc, activeCursor.DocumentId)
                : query.StartAfter(utc, activeCursor.DocumentId);
        }

        query = previous ? query.LimitToLast(pageSize + 1) : query.Limit(pageSize + 1);
        var docs = (await query.GetSnapshotAsync()).Documents;

        bool hasExtra = docs.Count > pageSize;
        var selected = previous
            ? docs.Skip(Math.Max(0, docs.Count - pageSize)).ToList()
            : docs.Take(pageSize).ToList();

        bool hasPrevious = previous ? hasExtra : activeCursor != null;
        bool hasNext = previous ? activeCursor != null : hasExtra;

        var items = selected.Count == 0 ? new List<T>() : await projectDocs(selected);
        return new CursorPageResult<T>
        {
            Items = items,
            HasPrevious = hasPrevious,
            HasNext = hasNext,
            CursorAnterior = hasPrevious && selected.Count > 0 ? EncodeDate("prev", getDateUtc(selected[0]), selected[0].Id) : null,
            CursorSiguiente = hasNext && selected.Count > 0 ? EncodeDate("next", getDateUtc(selected[^1]), selected[^1].Id) : null
        };
    }

    public static CursorPageResult<T> SliceInMemory<T>(IReadOnlyList<T> orderedItems, int pageSize, FirestoreDateCursor? cursor)
    {
        pageSize = pageSize > 0 ? pageSize : 20;
        int start = cursor is { IsDate: false } ? Math.Clamp(cursor.Index, 0, orderedItems.Count) : 0;
        var page = orderedItems.Skip(start).Take(pageSize).ToList();

        bool hasPrevious = start > 0;
        bool hasNext = start + page.Count < orderedItems.Count;

        return new CursorPageResult<T>
        {
            Items = page,
            HasPrevious = hasPrevious,
            HasNext = hasNext,
            CursorAnterior = hasPrevious ? EncodeIndex("prev", Math.Max(0, start - pageSize)) : null,
            CursorSiguiente = hasNext ? EncodeIndex("next", start + page.Count) : null
        };
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string token)
    {
        var padded = token.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 2) padded += "==";
        else if (mod == 3) padded += "=";
        else if (mod == 1) throw new FormatException("Invalid base64url length.");
        return Convert.FromBase64String(padded);
    }
}
