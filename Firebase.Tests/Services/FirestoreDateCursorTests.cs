using Firebase.Utils;
using Xunit;

namespace Firebase.Tests.Services;

public class FirestoreDateCursorTests
{
    [Fact]
    public void EncodeDate_And_TryDecode_RoundtripsUtcAndDocumentId()
    {
        var utc = new DateTime(2026, 4, 10, 15, 30, 45, DateTimeKind.Utc);
        var token = FirestoreDateCursor.EncodeDate("next", utc, "doc|with|pipes");

        var ok = FirestoreDateCursor.TryDecode(token, out var cursor, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(cursor);
        Assert.True(cursor!.IsDate);
        Assert.Equal("next", cursor.Direction);
        Assert.Equal(utc, cursor.DateUtc);
        Assert.Equal("doc|with|pipes", cursor.DocumentId);
    }

    [Fact]
    public void EncodeIndex_And_TryDecode_RoundtripsOffset()
    {
        var token = FirestoreDateCursor.EncodeIndex("prev", 40);

        var ok = FirestoreDateCursor.TryDecode(token, out var cursor, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(cursor);
        Assert.False(cursor!.IsDate);
        Assert.Equal("prev", cursor.Direction);
        Assert.Equal(40, cursor.Index);
    }

    [Theory]
    [InlineData("!!!invalid-base64!!!")]
    [InlineData("eA")]
    public void TryDecode_InvalidToken_ReturnsFalseWithError(string token)
    {
        var ok = FirestoreDateCursor.TryDecode(token, out var cursor, out var error);

        Assert.False(ok);
        Assert.Null(cursor);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SliceInMemory_PagesForwardAndBackwardWithoutCountLeak()
    {
        var items = Enumerable.Range(1, 5).ToList();

        var page1 = FirestoreDateCursor.SliceInMemory(items, pageSize: 2, cursor: null);
        Assert.Equal(new[] { 1, 2 }, page1.Items);
        Assert.False(page1.HasPrevious);
        Assert.True(page1.HasNext);
        Assert.Null(page1.CursorAnterior);
        Assert.NotNull(page1.CursorSiguiente);

        Assert.True(FirestoreDateCursor.TryDecode(page1.CursorSiguiente, out var c2, out _));
        var page2 = FirestoreDateCursor.SliceInMemory(items, pageSize: 2, cursor: c2);
        Assert.Equal(new[] { 3, 4 }, page2.Items);
        Assert.True(page2.HasPrevious);
        Assert.True(page2.HasNext);

        Assert.True(FirestoreDateCursor.TryDecode(page2.CursorSiguiente, out var c3, out _));
        var page3 = FirestoreDateCursor.SliceInMemory(items, pageSize: 2, cursor: c3);
        Assert.Equal(new[] { 5 }, page3.Items);
        Assert.True(page3.HasPrevious);
        Assert.False(page3.HasNext);
        Assert.Null(page3.CursorSiguiente);

        Assert.True(FirestoreDateCursor.TryDecode(page3.CursorAnterior, out var back2, out _));
        var backPage2 = FirestoreDateCursor.SliceInMemory(items, pageSize: 2, cursor: back2);
        Assert.Equal(new[] { 3, 4 }, backPage2.Items);
        Assert.True(backPage2.HasPrevious);
        Assert.True(backPage2.HasNext);
    }
}
