using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Cordon.Shared.Windows;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class ObservableCollectionReconcilerTests
{
    private sealed record Row(int Id, string Value);

    private static (ObservableCollection<Row> Target, List<NotifyCollectionChangedAction> Actions) Create(params Row[] rows)
    {
        var target = new ObservableCollection<Row>(rows);
        var actions = new List<NotifyCollectionChangedAction>();
        target.CollectionChanged += (_, e) => actions.Add(e.Action);
        return (target, actions);
    }

    [Fact]
    public void IdenticalRefresh_RaisesNoNotifications()
    {
        var (target, actions) = Create(new Row(1, "a"), new Row(2, "b"));

        target.ReconcileTo([new Row(1, "a"), new Row(2, "b")], r => r.Id);

        Assert.Empty(actions);
        Assert.Equal([new Row(1, "a"), new Row(2, "b")], target);
    }

    [Fact]
    public void ChangedItem_IsReplacedInPlace_OthersUntouched()
    {
        var first = new Row(1, "a");
        var (target, actions) = Create(first, new Row(2, "b"), new Row(3, "c"));

        target.ReconcileTo([new Row(1, "a"), new Row(2, "B"), new Row(3, "c")], r => r.Id);

        Assert.Equal([NotifyCollectionChangedAction.Replace], actions);
        Assert.Same(first, target[0]);
        Assert.Equal("B", target[1].Value);
    }

    [Fact]
    public void InsertRemoveAndReorder_ProduceDesiredOrder_WithoutReset()
    {
        var (target, actions) = Create(new Row(1, "a"), new Row(2, "b"), new Row(3, "c"));

        target.ReconcileTo([new Row(3, "c"), new Row(4, "d"), new Row(1, "a")], r => r.Id);

        Assert.Equal([3, 4, 1], target.Select(r => r.Id));
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
    }

    [Fact]
    public void EmptyDesired_ClearsTarget()
    {
        var (target, _) = Create(new Row(1, "a"), new Row(2, "b"));

        target.ReconcileTo(Array.Empty<Row>(), r => r.Id);

        Assert.Empty(target);
    }

    [Fact]
    public void DuplicateKeysInDesired_AreAllKept()
    {
        var (target, _) = Create(new Row(1, "x"));

        target.ReconcileTo([new Row(1, "a"), new Row(1, "b")], r => r.Id);

        Assert.Equal([new Row(1, "a"), new Row(1, "b")], target);
    }

    [Fact]
    public void RecordIdentityOverload_KeepsEqualRecords()
    {
        var kept = new Row(1, "a");
        var (target, actions) = Create(kept, new Row(2, "b"));

        target.ReconcileTo([new Row(1, "a"), new Row(5, "e")]);

        Assert.Same(kept, target[0]);
        Assert.Equal([1, 5], target.Select(r => r.Id));
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
    }
}
