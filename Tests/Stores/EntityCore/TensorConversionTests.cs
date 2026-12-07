using System.ComponentModel.DataAnnotations;
using Esiur.Core;
using Esiur.Data;
using Esiur.Resource;
using Esiur.Stores.EntityCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Esiur.Tests.EntityCore;

// docs/tensor-type.md, "Stores": a tensor in a binary column.
public sealed class TensorConversionTests
{
    static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    static DbContextOptions<LayerContext> OptionsFor(SqliteConnection connection)
        => new DbContextOptionsBuilder<LayerContext>().UseSqlite(connection).Options;

    static Tensor<float> Counting(params int[] shape)
    {
        var tensor = new Tensor<float>(shape);
        for (var i = 0; i < tensor.Length; i++)
            tensor.Span[i] = i;
        return tensor;
    }

    static async Task<byte[]?> ColumnAsync(SqliteConnection connection, string column, int id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT \"{column}\" FROM \"Layers\" WHERE \"Id\" = {id}";
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : (byte[]?)value;
    }

    static async Task SetColumnAsync(SqliteConnection connection, string column, int id, byte[] bytes)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE \"Layers\" SET \"{column}\" = $bytes WHERE \"Id\" = {id}";
        command.Parameters.AddWithValue("$bytes", bytes);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task ATensor_IsKeptInABinaryColumnAsItsStoredForm()
    {
        await using var connection = await OpenAsync();
        var options = OptionsFor(connection);
        var weights = Counting(2, 3);
        int id;

        await using (var context = new LayerContext(options))
        {
            await context.Database.EnsureCreatedAsync();

            var property = context.Model.FindEntityType(typeof(Layer))!.FindProperty(nameof(Layer.Weights))!;
            Assert.Equal("BLOB", property.GetColumnType());
            Assert.Equal(typeof(byte[]), property.GetValueConverter()!.ProviderClrType);

            var layer = new Layer { Name = "first", Weights = weights };
            context.Layers.Add(layer);
            await context.SaveChangesAsync();
            id = layer.Id;
        }

        Assert.Equal(weights.Compose(), await ColumnAsync(connection, nameof(Layer.Weights), id));
        Assert.Null(await ColumnAsync(connection, nameof(Layer.Counts), id));

        await using (var context = new LayerContext(options))
        {
            var loaded = await context.Layers.SingleAsync(x => x.Id == id);

            Assert.NotSame(weights, loaded.Weights);
            Assert.Equal(new[] { 2, 3 }, loaded.Weights!.Shape);
            Assert.Equal(weights.ToArray(), loaded.Weights.ToArray());
            Assert.Null(loaded.Counts);
        }
    }

    [Fact]
    public async Task AChangeMadeInPlace_IsSaved()
    {
        await using var connection = await OpenAsync();
        var options = OptionsFor(connection);
        int id;

        await using (var context = new LayerContext(options))
        {
            await context.Database.EnsureCreatedAsync();

            var layer = new Layer { Name = "first", Weights = Counting(2, 3), Counts = new Tensor<long>(new long[] { 1, 2 }, 2) };
            context.Layers.Add(layer);
            await context.SaveChangesAsync();
            id = layer.Id;

            // Nothing changed, nothing written.
            Assert.Equal(0, await context.SaveChangesAsync());

            // The tensor is the same object; only an element differs.
            layer.Weights.Span[4] = 42f;
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Equal(0, await context.SaveChangesAsync());
        }

        await using (var context = new LayerContext(options))
        {
            var loaded = await context.Layers.SingleAsync(x => x.Id == id);

            Assert.Equal(new[] { 0f, 1f, 2f, 3f, 42f, 5f }, loaded.Weights!.ToArray());
            Assert.Equal(new long[] { 1, 2 }, loaded.Counts!.ToArray());

            // Replaced by a tensor of another shape, then by nothing.
            loaded.Weights = Counting(4);
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Equal(Counting(4).Compose(), await ColumnAsync(connection, nameof(Layer.Weights), id));

            loaded.Weights = null;
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Null(await ColumnAsync(connection, nameof(Layer.Weights), id));
        }
    }

    [Fact]
    public async Task AColumnOfAnotherElementType_IsRefused()
    {
        await using var connection = await OpenAsync();
        var options = OptionsFor(connection);
        int id;

        await using (var context = new LayerContext(options))
        {
            await context.Database.EnsureCreatedAsync();

            var layer = new Layer { Name = "first", Weights = Counting(2) };
            context.Layers.Add(layer);
            await context.SaveChangesAsync();
            id = layer.Id;
        }

        await SetColumnAsync(connection, nameof(Layer.Weights), id, new Tensor<double>(new[] { 1.0, 2.0 }, 2).Compose());

        await using (var context = new LayerContext(options))
        {
            var exception = await Assert.ThrowsAsync<InvalidCastException>(
                () => context.Layers.SingleAsync(x => x.Id == id));

            Assert.Equal(
                "The column holds Tensor<Float64>[2] and the property is Tensor<Float32>; " +
                "the element type of a tensor is never converted.",
                exception.Message);
        }

        await SetColumnAsync(connection, nameof(Layer.Weights), id, new byte[] { 1, 2, 3 });

        await using (var context = new LayerContext(options))
        {
            var exception = await Assert.ThrowsAsync<FormatException>(
                () => context.Layers.SingleAsync(x => x.Id == id));

            Assert.Equal("The bytes are not a stored tensor.", exception.Message);
        }
    }

    [Fact]
    public async Task OneProperty_CanBeMappedByItself()
    {
        await using var connection = await OpenAsync();
        var options = new DbContextOptionsBuilder<SingleContext>().UseSqlite(connection).Options;

        await using (var context = new SingleContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Embeddings.Add(new Embedding { Vector = new Tensor<double>(new[] { 0.5, -0.5 }, 2) });
            await context.SaveChangesAsync();
        }

        await using (var context = new SingleContext(options))
        {
            var loaded = await context.Embeddings.SingleAsync();
            Assert.Equal(new[] { 0.5, -0.5 }, loaded.Vector!.ToArray());

            loaded.Vector.Span[1] = 7;
            Assert.Equal(1, await context.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task AResource_KeepsItsTensorThroughTheEntityStore()
    {
        await using var connection = await OpenAsync();

        var warehouse = new Warehouse();
        var store = await warehouse.Put("database", new EntityStore());
        DbContextOptions<ResourceContext>? options = null;
        options = new DbContextOptionsBuilder<ResourceContext>()
            .UseSqlite(connection)
            .UseEsiur(store, () => new ResourceContext(options!))
            .Options;

        try
        {
            await warehouse.Open();

            await using var context = new ResourceContext(options);
            await context.Database.EnsureCreatedAsync();

            var added = await context.Layers.AddResourceAsync(new LayerResource { Weights = Counting(2, 2) });

            added.Weights!.Span[3] = 9f;
            Assert.Equal(1, await context.SaveChangesAsync());

            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT \"Weights\" FROM \"Layers\" WHERE \"Id\" = {added.Id}";
            var stored = Assert.IsType<Tensor<float>>(Tensor.Parse((byte[])(await command.ExecuteScalarAsync())!));

            Assert.Equal(new[] { 2, 2 }, stored.Shape);
            Assert.Equal(new[] { 0f, 1f, 2f, 9f }, stored.ToArray());
        }
        finally
        {
            if (warehouse.IsOpen)
                await warehouse.Close();
        }
    }

    [Fact]
    public void TheComparer_ComparesShapeAndBytes()
    {
        var comparer = new TensorComparer<float>();
        var tensor = new Tensor<float>(new[] { 1f, float.NaN, 0f, 4f }, 2, 2);

        Assert.True(comparer.Equals(tensor, tensor));
        Assert.True(comparer.Equals(tensor, new Tensor<float>(tensor.ToArray(), 2, 2)));
        Assert.Equal(comparer.GetHashCode(tensor), comparer.GetHashCode(new Tensor<float>(tensor.ToArray(), 2, 2)));

        // The same elements in another shape, and a zero of the other sign.
        Assert.False(comparer.Equals(tensor, new Tensor<float>(tensor.ToArray(), 4)));
        Assert.False(comparer.Equals(tensor, new Tensor<float>(new[] { 1f, float.NaN, -0f, 4f }, 2, 2)));

        Assert.False(comparer.Equals(tensor, null));
        Assert.True(comparer.Equals(null, null));

        // The snapshot does not follow the tensor it was taken of.
        var snapshot = comparer.Snapshot(tensor);
        Assert.NotSame(tensor, snapshot);
        tensor.Span[0] = 2f;
        Assert.Equal(1f, snapshot.Span[0]);
        Assert.False(comparer.Equals(tensor, snapshot));
    }

    public sealed class Layer
    {
        [Key]
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public Tensor<float>? Weights { get; set; }

        public Tensor<long>? Counts { get; set; }
    }

    private sealed class LayerContext(DbContextOptions<LayerContext> options) : DbContext(options)
    {
        public DbSet<Layer> Layers => Set<Layer>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.UseEsiurTensors();
    }

    public sealed class Embedding
    {
        [Key]
        public int Id { get; set; }

        public Tensor<double>? Vector { get; set; }
    }

    private sealed class SingleContext(DbContextOptions<SingleContext> options) : DbContext(options)
    {
        public DbSet<Embedding> Embeddings => Set<Embedding>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Embedding>().Property(x => x.Vector).HasTensorConversion();
    }

    private sealed class ResourceContext(DbContextOptions<ResourceContext> options) : DbContext(options)
    {
        public DbSet<LayerResource> Layers => Set<LayerResource>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.UseEsiurTensors();
    }
}

public class LayerResource : IResource
{
    [Key]
    public int Id { get; set; }

    public Tensor<float>? Weights { get; set; }

    public Instance? Instance { get; set; }

    public event DestroyedEvent? OnDestroy;

    public AsyncReply<bool> Handle(
        ResourceOperation operation,
        IResourceContext? context = null)
        => new(true);

    public void Destroy() => OnDestroy?.Invoke(this);
}
