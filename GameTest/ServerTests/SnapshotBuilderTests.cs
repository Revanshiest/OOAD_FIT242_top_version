using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class SnapshotBuilderTests
{
    private static GameSnapshotBuilder CreateBuilder()
    {
        return new GameSnapshotBuilder(
            new HashSet<string> { "Pos", "Speed", "Angle", "HP", "Unsupported" },
            new DefaultSnapshotValueConverter());
    }

    [Fact]
    public void Capture_IncludesOnlyAllowedPropertiesAndConvertsValues()
    {
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("Pos", new Vector(3, -5));
        obj.setProperty("Angle", new MyAngle(6, 4));
        obj.setProperty("HP", 100);
        obj.setProperty("SecretToken", "do-not-leak");
        var id = game.AddObject(obj);

        var diff = CreateBuilder().Capture(game)!;
        Assert.NotNull(diff);
        Assert.Equal(0, diff.FromVersion);
        Assert.Equal(1, diff.ToVersion);
        Assert.Equal(1, game.CurrentSnapshot!.Version);
        var props = game.CurrentSnapshot.Objects[id];
        Assert.Equal(new[] { 3, -5 }, props["Pos"]);
        Assert.Equal(new SnapshotAngle(3, 2), props["Angle"]);
        Assert.Equal(100, props["HP"]);
        Assert.DoesNotContain("SecretToken", props.Keys);
    }

    [Fact]
    public void Capture_ReturnsNullAndDoesNotAdvanceVersionWhenVisibleStateDidNotChange()
    {
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("Pos", new Vector(1, 1));
        obj.setProperty("InternalCounter", 1);
        game.AddObject(obj);
        var builder = CreateBuilder();

        Assert.NotNull(builder.Capture(game));
        obj.setProperty("InternalCounter", 2);

        Assert.Null(builder.Capture(game));
        Assert.Equal(1, game.CurrentSnapshot!.Version);
    }

    [Fact]
    public void Capture_ProducesDiffWithOnlyChangedProperty()
    {
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("Pos", new Vector(1, 1));
        obj.setProperty("HP", 10);
        var id = game.AddObject(obj);
        var builder = CreateBuilder();
        builder.Capture(game);

        obj.setProperty("Pos", new Vector(2, 1));
        var diff = builder.Capture(game)!;
        Assert.NotNull(diff);
        Assert.Equal(1, diff.FromVersion);
        Assert.Equal(2, diff.ToVersion);
        Assert.Equal(new[] { 2, 1 }, diff.Upsert[id]["Pos"]);
        Assert.DoesNotContain("HP", diff.Upsert[id].Keys);
        Assert.Empty(diff.Removed);
    }

    [Fact]
    public void Capture_ReportsRemovedObject()
    {
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("HP", 10);
        var id = game.AddObject(obj);
        var builder = CreateBuilder();
        builder.Capture(game);

        game.RemoveObject(id);
        var diff = builder.Capture(game)!;
        Assert.NotNull(diff);
        Assert.Contains(id, diff.Removed);
        Assert.DoesNotContain(id, game.CurrentSnapshot!.Objects);
    }

    [Fact]
    public void Capture_ThrowsForUnsupportedAllowedPropertyType()
    {
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("Unsupported", new object());
        game.AddObject(obj);

        Assert.Throws<InvalidOperationException>(() => CreateBuilder().Capture(game));
    }

    [Fact]
    public void Capture_HandlesNestedDictionaryChangesAndSequenceLengthChanges()
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos", "Meta", "Name" },
            new DefaultSnapshotValueConverter());
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        var name = "ship-one";
        obj.setProperty("Pos", new Vector(1));
        obj.setProperty("Meta", new Dictionary<string, object?> { ["Count"] = 1, ["Label"] = "a" });
        obj.setProperty("Name", name);
        var id = game.AddObject(obj);

        builder.Capture(game);
        obj.setProperty("Meta", new Dictionary<string, object?> { ["Count"] = 1, ["Label"] = "a" });
        obj.setProperty("Name", name);
        Assert.Null(builder.Capture(game));

        obj.setProperty("Meta", new Dictionary<string, object?> { ["Count"] = 1 });
        var removedKeyDiff = builder.Capture(game)!;
        Assert.DoesNotContain("Pos", removedKeyDiff.Upsert[id].Keys);
        Assert.Equal(
            new Dictionary<string, object?> { ["Count"] = 1 },
            Assert.IsType<Dictionary<string, object?>>(removedKeyDiff.Upsert[id]["Meta"]));

        obj.setProperty("Pos", new Vector(1, 2));
        var lengthDiff = builder.Capture(game)!;
        Assert.Equal(new[] { 1, 2 }, lengthDiff.Upsert[id]["Pos"]);
    }

    [Fact]
    public void Capture_ReportsPropertyChangedToNull()
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Name" },
            new DefaultSnapshotValueConverter());
        var game = new GameContext("game-1");
        var obj = new StubObject();
        obj.Set("Name", "alpha");
        var id = game.AddObject(obj);
        builder.Capture(game);

        obj.Set("Name", null);
        var diff = builder.Capture(game)!;

        Assert.True(diff.Upsert[id].ContainsKey("Name"));
        Assert.Null(diff.Upsert[id]["Name"]);

        obj.Remove("Name");
        var removedDiff = builder.Capture(game)!;
        Assert.True(removedDiff.Upsert[id].ContainsKey("Name"));
        Assert.Null(removedDiff.Upsert[id]["Name"]);
    }

    [Fact]
    public void Capture_HandlesNestedDictionaryWithReplacedKey()
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Meta" },
            new DefaultSnapshotValueConverter());
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("Meta", new Dictionary<string, object?> { ["Count"] = 1, ["Label"] = "a" });
        var id = game.AddObject(obj);
        builder.Capture(game);

        obj.setProperty("Meta", new Dictionary<string, object?> { ["Count"] = 1, ["Other"] = 2 });
        var diff = builder.Capture(game)!;

        Assert.Equal(
            new Dictionary<string, object?> { ["Count"] = 1, ["Other"] = 2 },
            Assert.IsType<Dictionary<string, object?>>(diff.Upsert[id]["Meta"]));
    }

    [Fact]
    public void Capture_ReportsMultipleRemovedObjectsSorted()
    {
        var game = new GameContext("game-1");
        var first = new PropertyBagObject();
        first.setProperty("HP", 1);
        var second = new PropertyBagObject();
        second.setProperty("HP", 2);
        var firstId = game.AddObject(first);
        var secondId = game.AddObject(second);
        var builder = CreateBuilder();
        builder.Capture(game);

        game.RemoveObject(firstId);
        game.RemoveObject(secondId);
        var diff = builder.Capture(game)!;

        Assert.Equal(new[] { firstId, secondId }.OrderBy(id => id, StringComparer.Ordinal), diff.Removed);
    }

    [Fact]
    public void Capture_DisposesSequenceEnumeratorsWhenComparing()
    {
        var disposed = 0;
        var converter = new DisposableSequenceConverter(() => disposed++);
        var builder = new GameSnapshotBuilder(new HashSet<string> { "Items" }, converter);
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();
        obj.setProperty("Items", new[] { 1, 2 });
        game.AddObject(obj);

        Assert.NotNull(builder.Capture(game));
        Assert.Null(builder.Capture(game));
        Assert.Equal(2, disposed);
    }

    [Fact]
    public void Builders_ThrowArgumentNullException_WhenDependenciesAreNull()
    {
        Assert.Throws<ArgumentNullException>(() => new GameSnapshotBuilder(null!, new DefaultSnapshotValueConverter()));
        Assert.Throws<ArgumentNullException>(() => new GameSnapshotBuilder(new HashSet<string>(), null!));
        Assert.Throws<ArgumentNullException>(() => new PropertyBagObject().setProperty(null!, new object()));
        Assert.Throws<ArgumentNullException>(() => CreateBuilder().Capture(null!));
    }

    private sealed class DisposableSequenceConverter(Action onDispose) : ISnapshotValueConverter
    {
        public object? Convert(object? value) => new DisposableSequence(onDispose);
    }

    private sealed class DisposableSequence(Action onDispose) : System.Collections.IEnumerable
    {
        public System.Collections.IEnumerator GetEnumerator() => new DisposableEnumerator(onDispose);
    }

    private sealed class DisposableEnumerator(Action onDispose) : System.Collections.IEnumerator, IDisposable
    {
        private bool _moved;

        public object Current => 1;

        public bool MoveNext()
        {
            if (_moved)
            {
                return false;
            }

            _moved = true;
            return true;
        }

        public void Reset() => _moved = false;

        public void Dispose() => onDispose();
    }

    private sealed class StubObject : IUObject
    {
        private readonly Dictionary<string, object?> _properties = new(StringComparer.Ordinal);

        public void Set(string key, object? value) => _properties[key] = value;

        public void Remove(string key) => _properties.Remove(key);

        public void setProperty(string key, object value) => _properties[key] = value;

        public object getProperty(string key)
        {
            if (!_properties.TryGetValue(key, out var value))
            {
                throw new KeyNotFoundException(key);
            }

            return value!;
        }
    }
}
