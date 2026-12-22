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

    [Fact]
    public void HttpServer_ClosesConnectionThatDoesNotSendItsRequest()
    {
        var server = new Esiur.Net.Http.HttpServer { RequestTimeout = 0 };
        var connection = new ClosingHttpConnection();
        server.Add(connection);

        try
        {
            // It owes its first request from the start.
            System.Threading.Thread.Sleep(30);
            Assert.True(connection.RequestAwaitedMilliseconds >= 20);

            // No limit, nothing closed.
            server.CloseSlowRequests();
            Assert.False(connection.Closed);

            server.RequestTimeout = 1;
            System.Threading.Thread.Sleep(1100);
            server.CloseSlowRequests();
            Assert.True(connection.Closed);
        }
        finally
        {
            server.Handle(Esiur.Resource.ResourceOperation.Terminate);
        }
    }

    // These connections have no socket, so closing one is seen here and not in an event.
    sealed class ClosingHttpConnection : Esiur.Net.Http.HttpConnection
    {
        public bool Closed;
        public override void Close() { Closed = true; base.Close(); }
    }

    [Fact]
    public void HttpServer_RefusesConnectionsPastItsLimit()
    {
        var server = new Esiur.Net.Http.HttpServer { MaximumConnections = 1, RequestTimeout = 0 };
        var first = new Esiur.Net.Http.HttpConnection();
        var second = new ClosingHttpConnection();

        try
        {
            server.Add(first);
            server.Add(second);
            Assert.Equal(new[] { first }, server.Connections.ToArray());
            Assert.True(second.Closed);
        }
        finally
        {
            server.Handle(Esiur.Resource.ResourceOperation.Terminate);
        }
    }

    [Fact]
    public void TypesMadeForReceivedMetadata_AreBounded()
    {
        var warehouse = new Esiur.Resource.Warehouse();
        var element = typeof(SecurityHardeningTests);

        // A shape seen before is given again and not counted.
        var first = WireTypes.MakeArray(element, warehouse);
        var before = WireTypes.Made;
        Assert.Same(first, WireTypes.MakeArray(element, warehouse));
        Assert.Equal(before, WireTypes.Made);

        // One that this node declares is known, whatever the limit.
        warehouse.Configuration.Parser.MaximumWireTypes = 1;
        WireTypes.Know(typeof(Map<SecurityHardeningTests, int>));
        Assert.Equal(
            typeof(Map<SecurityHardeningTests, int>),
            WireTypes.MakeGeneric(typeof(Map<,>), new[] { element, typeof(int) }, warehouse));

        // A new one past the limit is refused.
        Assert.Throws<ParserLimitException>(
            () => WireTypes.MakeGeneric(typeof(Map<,>), new[] { element, typeof(long) }, warehouse));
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
