using System.ComponentModel.DataAnnotations;
using Esiur.Data;
using Esiur.Stores.EntityCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Esiur.Tests.EntityCore;

// docs/tensor-ragged.md, "Stored form": a ragged tensor in a binary column.
public sealed class RaggedTensorConversionTests
{
    static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    static DbContextOptions<BatchContext> OptionsFor(SqliteConnection connection)
        => new DbContextOptionsBuilder<BatchContext>().UseSqlite(connection).Options;

    static RaggedTensor<int> Tokens() => RaggedTensor<int>.FromRows(new[] { 1, 2, 3 }, new int[0], new[] { 4 });

    static async Task<byte[]?> ColumnAsync(SqliteConnection connection, int id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT \"Tokens\" FROM \"Batches\" WHERE \"Id\" = {id}";
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : (byte[]?)value;
    }

    static async Task SetColumnAsync(SqliteConnection connection, int id, byte[] bytes)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE \"Batches\" SET \"Tokens\" = $bytes WHERE \"Id\" = {id}";
        command.Parameters.AddWithValue("$bytes", bytes);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task ARaggedTensor_IsKeptInABinaryColumnAsItsStoredForm()
    {
        await using var connection = await OpenAsync();
        var options = OptionsFor(connection);
        var tokens = Tokens();
        int id;

        await using (var context = new BatchContext(options))
        {
            await context.Database.EnsureCreatedAsync();

            var property = context.Model.FindEntityType(typeof(Batch))!.FindProperty(nameof(Batch.Tokens))!;
            Assert.Equal("BLOB", property.GetColumnType());
            Assert.Equal(typeof(byte[]), property.GetValueConverter()!.ProviderClrType);

            var batch = new Batch { Tokens = tokens };
            context.Batches.Add(batch);
            await context.SaveChangesAsync();
            id = batch.Id;

            // Nothing changed, nothing written; an element changed in place is.
            Assert.Equal(0, await context.SaveChangesAsync());
            batch.Tokens.Values.Span[3] = 40;
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Equal(0, await context.SaveChangesAsync());
        }

        var stored = await ColumnAsync(connection, id);
        var read = Assert.IsType<RaggedTensor<int>>(RaggedTensor.Parse(stored!));
        Assert.Equal(new[] { 1, 2, 3, 40 }, read.Values.ToArray());

        await using (var context = new BatchContext(options))
        {
            var loaded = await context.Batches.SingleAsync(x => x.Id == id);

            Assert.Equal("Ragged<Int32>[3,~]", loaded.Tokens!.ToString());
            Assert.Equal(new uint[] { 0, 3, 3, 4 }, loaded.Tokens.Offsets[0]);
            Assert.Equal(new[] { 1, 2, 3, 40 }, loaded.Tokens.Values.ToArray());
            Assert.Null(loaded.Lengths);

            // Replaced by other rows, then by nothing.
            loaded.Tokens = RaggedTensor<int>.FromRows(new[] { 7 }, new[] { 8, 9 });
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Equal(loaded.Tokens.Compose(), await ColumnAsync(connection, id));

            loaded.Tokens = null;
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Null(await ColumnAsync(connection, id));
        }
    }

    [Fact]
    public async Task AColumnThatIsNotTheRaggedTensorOfTheProperty_IsRefused()
    {
        await using var connection = await OpenAsync();
        var options = OptionsFor(connection);
        int id;

        await using (var context = new BatchContext(options))
        {
            await context.Database.EnsureCreatedAsync();

            var batch = new Batch { Tokens = Tokens() };
            context.Batches.Add(batch);
            await context.SaveChangesAsync();
            id = batch.Id;
        }

        await SetColumnAsync(connection, id, RaggedTensor<long>.FromRows(new long[] { 1 }, new long[] { 2, 3 }).Compose());

        await using (var context = new BatchContext(options))
        {
            var exception = await Assert.ThrowsAsync<InvalidCastException>(
                () => context.Batches.SingleAsync(x => x.Id == id));

            Assert.Equal(
                "The column holds Ragged<Int64>[2,~] and the property is RaggedTensor<Int32>; " +
                "the element type of a tensor is never converted.",
                exception.Message);
        }

        // A dense tensor is not a ragged one.
        await SetColumnAsync(connection, id, new Tensor<int>(new[] { 1, 2 }, 2).Compose());

        await using (var context = new BatchContext(options))
        {
            var exception = await Assert.ThrowsAsync<FormatException>(
                () => context.Batches.SingleAsync(x => x.Id == id));

            Assert.Equal("The bytes are not a stored ragged tensor.", exception.Message);
        }
    }

    [Fact]
    public async Task OneProperty_CanBeMappedByItself()
    {
        await using var connection = await OpenAsync();
        var options = new DbContextOptionsBuilder<SingleBatchContext>().UseSqlite(connection).Options;

        await using (var context = new SingleBatchContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Batches.Add(new Batch { Tokens = Tokens() });
            await context.SaveChangesAsync();
        }

        await using (var context = new SingleBatchContext(options))
        {
            var loaded = await context.Batches.SingleAsync();
            Assert.Equal(new[] { 1, 2, 3, 4 }, loaded.Tokens!.Values.ToArray());

            loaded.Tokens.Values.Span[0] = 9;
            Assert.Equal(1, await context.SaveChangesAsync());
        }
    }

    [Fact]
    public void TheComparer_ComparesShapeOffsetsAndBytes()
    {
        var comparer = new RaggedTensorComparer<int>();
        var tokens = Tokens();

        Assert.True(comparer.Equals(tokens, tokens));
        Assert.True(comparer.Equals(tokens, Tokens()));
        Assert.Equal(comparer.GetHashCode(tokens), comparer.GetHashCode(Tokens()));

        // The same elements split into other rows.
        Assert.False(comparer.Equals(tokens, RaggedTensor<int>.FromRows(new[] { 1, 2 }, new[] { 3 }, new[] { 4 })));
        Assert.False(comparer.Equals(tokens, RaggedTensor<int>.FromRows(new[] { 1, 2, 3, 4 })));

        Assert.False(comparer.Equals(tokens, null));
        Assert.True(comparer.Equals(null, null));

        // The snapshot does not follow the value it was taken of.
        var snapshot = comparer.Snapshot(tokens);
        Assert.NotSame(tokens, snapshot);
        tokens.Values.Span[0] = 5;
        Assert.Equal(1, snapshot.Values.Span[0]);
        Assert.False(comparer.Equals(tokens, snapshot));
    }

    public sealed class Batch
    {
        [Key]
        public int Id { get; set; }

        public RaggedTensor<int>? Tokens { get; set; }

        public RaggedTensor<float>? Lengths { get; set; }
    }

    private sealed class BatchContext(DbContextOptions<BatchContext> options) : DbContext(options)
    {
        public DbSet<Batch> Batches => Set<Batch>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.UseEsiurTensors();
    }

    private sealed class SingleBatchContext(DbContextOptions<SingleBatchContext> options) : DbContext(options)
    {
        public DbSet<Batch> Batches => Set<Batch>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var batch = modelBuilder.Entity<Batch>();
            batch.Property(x => x.Tokens).HasRaggedTensorConversion();
            batch.Ignore(x => x.Lengths);
        }
    }
}
