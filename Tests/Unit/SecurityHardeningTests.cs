using System.Net.Sockets;
using Esiur.Data;
using Esiur.Net.Sockets;
using Esiur.Proxy;

namespace Esiur.Tests.Unit;

/// <summary>
/// What a peer sends is not trusted to be well formed, and what a remote node names its types
/// and members is not trusted to be an identifier.
/// </summary>
public sealed class SecurityHardeningTests
{
    [Theory]
    [InlineData("Name")]
    [InlineData("_name2")]
    [InlineData("Größe")]
    public void GeneratorAcceptsIdentifiers(string name)
        => Assert.True(TypeDefGenerator.IsIdentifier(name));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("2name")]
    [InlineData("class")]
    [InlineData("a b")]
    [InlineData("X { get; set; } static void F() { } public int Y")]
    [InlineData("a\nb")]
    [InlineData("a.b")]
    [InlineData("a;")]
    public void GeneratorRefusesAnythingElse(string? name)
        => Assert.False(TypeDefGenerator.IsIdentifier(name!));

    [Fact]
    public void ConstantValuesAreWrittenAsLiterals()
    {
        Assert.Equal("5", TypeDefGenerator.ToConstantLiteral(5, "T", "C"));
        Assert.Equal("true", TypeDefGenerator.ToConstantLiteral(true, "T", "C"));
        Assert.Equal("1.5d", TypeDefGenerator.ToConstantLiteral(1.5, "T", "C"));
        Assert.Equal(
            "\"0; System.Environment.Exit(1); //\\\"\"",
            TypeDefGenerator.ToConstantLiteral("0; System.Environment.Exit(1); //\"", "T", "C"));
        Assert.Throws<InvalidDataException>(
            () => TypeDefGenerator.ToConstantLiteral(new object(), "T", "C"));
    }

    [Fact]
    public void HeaderAtTheEndOfItsContainer_IsMissingData()
    {
        // An Int64 header followed by its eight bytes, with the container ending before it.
        var data = new byte[] { 0x00, (byte)TduIdentifier.Int64, 1, 2, 3, 4, 5, 6, 7, 8 };

        var parsed = ParsedTdu.ParseSync(data, 1, 1, null!);

        Assert.Equal(TduClass.Invalid, parsed.Class);
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.ConnectionAborted, true)]
    [InlineData(SocketError.TooManyOpenSockets, true)]
    [InlineData(SocketError.Interrupted, false)]
    [InlineData(SocketError.OperationAborted, false)]
    [InlineData(SocketError.NotSocket, false)]
    public void OnlyAClosedListenerEndsAccepting(SocketError error, bool continues)
        => Assert.Equal(continues, TcpSocket.IsConnectionAcceptError(error));
}
