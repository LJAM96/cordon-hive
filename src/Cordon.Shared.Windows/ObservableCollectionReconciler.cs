using System.Collections.ObjectModel;

namespace Cordon.Shared.Windows;

/// <summary>
/// Updates a bound <see cref="ObservableCollection{T}"/> in place to match a freshly loaded list.
/// Clearing and re-adding every item on each background refresh makes list controls tear down and
/// re-create (and, for ListView, re-animate) every row, which reads as flashing and loses scroll
/// position. Reconciling keeps unchanged items untouched and only emits the minimal
/// remove / move / replace / insert notifications.
/// </summary>
public static class ObservableCollectionReconciler
{
    /// <param name="target">The bound collection to update.</param>
    /// <param name="desired">The new contents, in display order.</param>
    /// <param name="keySelector">Stable identity of an item (e.g. device or notification id).</param>
    /// <param name="itemComparer">
    /// Decides whether an item with a matching key changed and must be replaced. Defaults to
    /// <see cref="EqualityComparer{T}.Default"/> (value equality for records, reference equality for classes).
    /// </param>
    public static void ReconcileTo<T, TKey>(
        this ObservableCollection<T> target,
        IReadOnlyList<T> desired,
        Func<T, TKey> keySelector,
        IEqualityComparer<T>? itemComparer = null)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(keySelector);

        itemComparer ??= EqualityComparer<T>.Default;
        var keyComparer = EqualityComparer<TKey>.Default;

        // 1. Drop items whose identity is gone (from the end so indices stay valid).
        var desiredKeys = new HashSet<TKey>(keyComparer);
        foreach (var item in desired)
        {
            desiredKeys.Add(keySelector(item));
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(keySelector(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        // 2. Walk the desired order: keep, move, replace, or insert.
        for (var i = 0; i < desired.Count; i++)
        {
            var wanted = desired[i];
            var key = keySelector(wanted);

            if (i < target.Count && keyComparer.Equals(keySelector(target[i]), key))
            {
                if (!itemComparer.Equals(target[i], wanted))
                {
                    target[i] = wanted;
                }

                continue;
            }

            var existingIndex = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (keyComparer.Equals(keySelector(target[j]), key))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                target.Move(existingIndex, i);
                if (!itemComparer.Equals(target[i], wanted))
                {
                    target[i] = wanted;
                }
            }
            else
            {
                target.Insert(i, wanted);
            }
        }

        // 3. Trailing leftovers (only possible with duplicate keys in the old contents).
        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    /// <summary>Reconciles using each item itself as its identity (suited to immutable records).</summary>
    public static void ReconcileTo<T>(this ObservableCollection<T> target, IReadOnlyList<T> desired)
        where T : notnull =>
        target.ReconcileTo(desired, static item => item);
}
