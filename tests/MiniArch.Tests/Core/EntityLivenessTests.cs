namespace MiniArchTests.Core;

// Every entry point that requires a live entity shares one check and one
// diagnosis of why a handle is not alive.
public sealed class EntityLivenessTests
{
    private readonly record struct Position(int X, int Y);

    public static TheoryData<string> Entries => new() { "Get", "GetRef", "Set", "Access", "Destroy", "Clone", "Add", "Remove" };

    [Theory]
    [MemberData(nameof(Entries))]
    public void Never_created_handle_is_reported_as_nonexistent(string entry)
    {
        using var world = new World();
        world.Create(new Position(1, 1));

        var ex = Assert.Throws<InvalidOperationException>(() => Call(world, entry, new Entity(5, 1)));

        Assert.Contains("does not exist", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public void Destroyed_handle_is_reported_as_no_longer_alive_with_an_empty_slot(string entry)
    {
        using var world = new World();
        var entity = world.Create(new Position(1, 1));
        world.Destroy(entity);

        var ex = Assert.Throws<InvalidOperationException>(() => Call(world, entry, entity));

        Assert.Contains("no longer alive", ex.Message);
        Assert.Contains("is empty", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public void Stale_handle_to_a_reused_slot_names_the_current_version(string entry)
    {
        using var world = new World();
        var stale = world.Create(new Position(1, 1));
        world.Destroy(stale);
        var reused = world.Create(new Position(2, 2));
        Assert.Equal(stale.Id, reused.Id);

        var ex = Assert.Throws<InvalidOperationException>(() => Call(world, entry, stale));

        Assert.Contains("no longer alive", ex.Message);
        Assert.Contains($"now holds version {reused.Version}", ex.Message);
    }

    private static void Call(World world, string entry, Entity entity)
    {
        switch (entry)
        {
            case "Get": world.Get<Position>(entity); break;
            case "GetRef": world.GetRef<Position>(entity); break;
            case "Set": world.Set(entity, new Position(9, 9)); break;
            case "Access": world.Access(entity); break;
            case "Destroy": world.Destroy(entity); break;
            case "Clone": world.Clone(entity); break;
            case "Add": world.Add(entity, 1L); break;
            case "Remove": world.Remove<Position>(entity); break;
            default: throw new ArgumentOutOfRangeException(nameof(entry));
        }
    }
}
