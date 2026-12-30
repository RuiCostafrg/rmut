using System.Text.Json;
using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class SourceEditTests
{
    [Fact]
    public void RangesCountUtf16UnitsAndKeepTheRestOfTheFile()
    {
        var prefix = new string('é', 1_000_000) + "😀\r\n";
        var edit = new NativeRunner.SourceEdit(prefix.Length, 4, "{ return default; }");
        Assert.Equal(prefix + "{ return default; }\r\n", edit.Apply(prefix + "{😀}\r\n"));
    }

    [Fact]
    public void ReplacementMayEndAtTheEndOfTheFile()
    {
        Assert.Equal("a", new NativeRunner.SourceEdit(1, 2, "").Apply("a😀"));
    }

    [Fact]
    public void MissingReplacementIsNotADeletion()
    {
        var edit = JsonSerializer.Deserialize<NativeRunner.SourceEdit>(
            """{"offset":0,"length":1}""", JsonSerializerOptions.Web);
        Assert.Throws<IOException>(() => edit!.Validate("a"));
        Assert.Throws<IOException>(() => edit!.Apply("a"));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, -1)]
    [InlineData(5, 0)]
    [InlineData(1, int.MaxValue)]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    public void RejectsInvalidRanges(int offset, int length)
    {
        var edit = new NativeRunner.SourceEdit(offset, length, "-");
        Assert.Throws<IOException>(() => edit.Validate("a😀b"));
        Assert.Throws<IOException>(() => edit.Apply("a😀b"));
    }

    [Theory]
    [InlineData("""{"length":1,"replacement":"-"}""")]
    [InlineData("""{"offset":0,"replacement":"-"}""")]
    public void MissingCoordinatesAreNotZero(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NativeRunner.SourceEdit>(json, JsonSerializerOptions.Web));
    }
}
