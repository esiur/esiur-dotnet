namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;

[Resource]
public partial class TensorCastNode
{
    // A rectangular array is a tensor to the peer and an array to this class.
    [Export]
    float[,] matrix = new float[0, 2];

    [Export]
    public float Sum(float[] values) => values.Sum();

    [Export]
    public Tensor<float> Echo([TensorShape(3)] Tensor<float> input) => input;

    [Export]
    public Tensor<double> Any(Tensor<double> input) => input;

    [Export]
    public double[,] Transpose(double[,] input)
    {
        var result = new double[input.GetLength(1), input.GetLength(0)];

        for (var row = 0; row < input.GetLength(0); row++)
            for (var column = 0; column < input.GetLength(1); column++)
                result[column, row] = input[row, column];

        return result;
    }
}

// docs/tensor-type.md, "Tooling": the casting rules where they meet a live connection.
[Collection("Integration")]
public class TensorCastingIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static async Task<(IntegrationCluster Cluster, TensorCastNode Node, EpResource Remote)> StartAsync()
    {
        TensorCastNode? node = null;

        var cluster = await IntegrationCluster
            .StartAsync(async warehouse =>
            {
                var permissions = new AllowPropertySetPermissions();
                warehouse.RegisterManager(permissions);

                node = await warehouse.Put("sys/cast", new TensorCastNode());
                node.Instance!.Managers.Add(permissions);
            })
            .WaitAsync(Timeout);

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/cast"))
            .WaitAsync(Timeout);

        return (cluster, node!, remote);
    }

    sealed class AllowPropertySetPermissions : IPermissionsManager
    {
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(
            IResource resource,
            Session session,
            ActionType action,
            MemberDef member,
            object inquirer = null!)
            => action == ActionType.SetProperty ? Ruling.Allowed : Ruling.DontCare;

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(20);
        }
    }

    static ushort FunctionIndex(EpResource remote, string name)
        => remote.Instance.Definition.GetFunctionDefByName(name).Index;

    static async Task<object> Await(AsyncReply reply)
        => await Task.Run(async () => await reply).WaitAsync(Timeout);

    static async Task<string> ErrorOf(AsyncReply reply)
    {
        var exception = await Assert.ThrowsAsync<AsyncException>(() => Await(reply));
        return exception.Message;
    }

    [Fact]
    public async Task AListOfNumbers_IsTakenWhereARank1TensorIsDeclared()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var echoed = await Await(remote._Invoke(FunctionIndex(remote, "Echo"), new object[] { new object[] { 1, 2.5, 3L } }));
        var tensor = Assert.IsType<Tensor<float>>(echoed);
        Assert.Equal(new[] { 3 }, tensor.Shape);
        Assert.Equal(new float[] { 1, 2.5f, 3 }, tensor.ToArray());

        // A typed list of another numeric type converts element by element as well.
        var fromInts = await Await(remote._Invoke(FunctionIndex(remote, "Any"), new object[] { new[] { 1, 2 } }));
        Assert.Equal(new double[] { 1, 2 }, Assert.IsType<Tensor<double>>(fromInts).ToArray());

        // The list stands for the tensor it becomes, so the declared shape still holds: the
        // client refuses before sending, and the node refuses what reaches it anyway.
        var refused = Assert.Throws<ArgumentException>(() =>
            remote._Invoke(FunctionIndex(remote, "Echo"), new object[] { new object[] { 1, 2 } }));
        Assert.Equal(
            "Argument `input` of `Echo` is declared Tensor<Float32>[3] and cannot hold Tensor<Float32>[2].",
            refused.Message);

        var message = await ErrorOf(cluster.Connection.SendInvoke(
            remote.ResourceInstanceId, FunctionIndex(remote, "Echo"), new object[] { new object[] { 1, 2 } }));
        Assert.Contains("is declared Tensor<Float32>[3] and cannot hold Tensor<Float32>[2]", message);

        // An item that does not convert is refused by the client, which sends the tensor and
        // not the list, and by the node when a list reaches it as it is.
        var badItem = Assert.Throws<InvalidCastException>(() => remote._Invoke(
            FunctionIndex(remote, "Echo"), new object[] { new object[] { 1, "two", 3 } }));
        Assert.Contains("item 1", badItem.Message);

        var answered = await ErrorOf(cluster.Connection.SendInvoke(
            remote.ResourceInstanceId, FunctionIndex(remote, "Echo"), new object[] { new object[] { 1, "two", 3 } }));
        Assert.Contains("Cannot bind the arguments of `Echo`", answered);
        Assert.Contains("item 1", answered);
    }

    [Fact]
    public async Task ANodeConvertsWhatASenderLeftAsItWas()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        // SendInvoke is the wire request without the client's own conversion: the list and the
        // tensor arrive as they are, as they would from a library that does not convert.
        var echoed = await Await(cluster.Connection.SendInvoke(
            remote.ResourceInstanceId, FunctionIndex(remote, "Echo"), new object[] { new object[] { 1, 2.5, 3L } }));
        Assert.Equal(new float[] { 1, 2.5f, 3 }, Assert.IsType<Tensor<float>>(echoed).ToArray());

        var sum = await Await(cluster.Connection.SendInvoke(
            remote.ResourceInstanceId, FunctionIndex(remote, "Sum"),
            new object[] { new Tensor<float>(new float[] { 1, 2, 3.5f }, 3) }));
        Assert.Equal(6.5f, Convert.ToSingle(sum));
    }

    [Fact]
    public void AClientSendsTheDeclaredForm()
    {
        var warehouse = new Warehouse();
        var function = new LocalTypeDef(typeof(TensorCastNode), warehouse).GetFunctionDefByName("Echo");
        var sum = new LocalTypeDef(typeof(TensorCastNode), warehouse).GetFunctionDefByName("Sum");

        // A list becomes the tensor; the caller's array is not changed.
        var given = new object[] { new object[] { 1, 2, 3 } };
        var sent = Assert.IsType<object[]>(EpConnection.ConformArguments(function, given));
        Assert.NotSame(given, sent);
        Assert.IsType<object[]>(given[0]);
        Assert.Equal(new float[] { 1, 2, 3 }, Assert.IsType<Tensor<float>>(sent[0]).ToArray());

        var indexed = new Map<byte, object> { [0] = new List<double> { 4, 5, 6 } };
        var sentIndexed = Assert.IsType<Map<byte, object>>(EpConnection.ConformArguments(function, indexed));
        Assert.IsType<List<double>>(indexed[0]);
        Assert.Equal(new float[] { 4, 5, 6 }, Assert.IsType<Tensor<float>>(sentIndexed[0]).ToArray());

        Assert.IsType<Tensor<float>>(EpConnection.ConformArguments(function, new[] { 7, 8, 9 }));

        // A rank-1 tensor becomes the list; anything that needs no change is passed through.
        var vector = new Tensor<float>(new float[] { 1, 2 }, 2);
        Assert.Equal(new float[] { 1, 2 },
            Assert.IsType<float[]>(Assert.IsType<object[]>(EpConnection.ConformArguments(sum, new object[] { vector }))[0]));

        var unchanged = new object[] { new Tensor<float>(3) };
        Assert.Same(unchanged, EpConnection.ConformArguments(function, unchanged));

        var matrix = new object[] { new Tensor<float>(2, 2) };
        Assert.Same(matrix, EpConnection.ConformArguments(sum, matrix));

        var doubles = new object[] { new Tensor<double>(2) };
        Assert.Same(doubles, EpConnection.ConformArguments(sum, doubles));
    }

    [Fact]
    public async Task ARank1Tensor_IsTakenWhereAListIsDeclared()
    {
        var (cluster, _, remote) = await StartAsync();
        await using var __ = cluster;

        var sum = await Await(remote._Invoke(
            FunctionIndex(remote, "Sum"), new object[] { new Tensor<float>(new float[] { 1, 2, 3.5f }, 3) }));
        Assert.Equal(6.5f, Convert.ToSingle(sum));

        // No flattening, and no conversion of the element type.
        var matrix = await ErrorOf(remote._Invoke(FunctionIndex(remote, "Sum"), new object[] { new Tensor<float>(2, 2) }));
        Assert.Contains("only a tensor of rank 1 converts to a list", matrix);

        var doubles = await ErrorOf(remote._Invoke(FunctionIndex(remote, "Sum"), new object[] { new Tensor<double>(2) }));
        Assert.Contains("the element type of a tensor is never converted", doubles);
    }

    [Fact]
    public async Task ARectangularArray_TravelsAsATensor()
    {
        var (cluster, node, remote) = await StartAsync();
        await using var __ = cluster;

        var declared = Assert.IsType<TruTensor>(remote.Instance.Definition.GetPropertyDefByName("Matrix").ValueType);
        Assert.Equal(new[] { TruTensor.FreeSize, TruTensor.FreeSize }, declared.Sizes);

        var index = remote.Instance.Definition.GetPropertyDefByName("Matrix").Index;

        // Node to client.
        node.Matrix = new float[,] { { 1, 2 }, { 3, 4 }, { 5, 6 } };

        await WaitUntilAsync(() =>
            remote.TryGetPropertyValue(index, out var value) && value is Tensor<float> { Length: 6 });

        remote.TryGetPropertyValue(index, out var updated);
        var tensor = Assert.IsType<Tensor<float>>(updated);
        Assert.Equal(new[] { 3, 2 }, tensor.Shape);
        Assert.Equal(new float[] { 1, 2, 3, 4, 5, 6 }, tensor.ToArray());

        // Client to node, as a tensor and as an array.
        await Await(remote.SetResourcePropertyAsync(index, new Tensor<float>(new float[] { 9, 8 }, 1, 2)));
        Assert.Equal(new float[,] { { 9, 8 } }, node.Matrix);

        await Await(remote.SetResourcePropertyAsync(index, new float[,] { { 7 }, { 6 } }));
        Assert.Equal(new float[,] { { 7 }, { 6 } }, node.Matrix);

        // The rank comes from the CLR type and is part of the declaration.
        var rank = Assert.Throws<ArgumentException>(() => remote.SetResourcePropertyAsync(index, new Tensor<float>(2, 2, 2)));
        Assert.Equal(
            "Property `Matrix` is declared Tensor<Float32>[*,*] and cannot hold Tensor<Float32>[2,2,2].",
            rank.Message);

        // A value that is no tensor at all is answered, not left to time out.
        var text = await ErrorOf(cluster.Connection.SendSetProperty(remote.ResourceInstanceId, index, "text"));
        Assert.Contains("Cannot convert String to Float32[,]", text);
        Assert.Equal(new float[,] { { 7 }, { 6 } }, node.Matrix);

        // Arguments and return values.
        var transposed = await Await(remote._Invoke(
            FunctionIndex(remote, "Transpose"), new object[] { new double[,] { { 1, 2, 3 }, { 4, 5, 6 } } }));
        var result = Assert.IsType<Tensor<double>>(transposed);
        Assert.Equal(new[] { 3, 2 }, result.Shape);
        Assert.Equal(new double[] { 1, 4, 2, 5, 3, 6 }, result.ToArray());
    }
}
