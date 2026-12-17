using System.Collections.ObjectModel;

namespace SVL.Avalonia.Services;

/// <summary>保留未变化的列表项及其控件，不因状态刷新而 Reset 整个列表。</summary>
public static class ObservableListSync
{
    public static void Apply<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        var desired = source.ToArray();
        var comparer = EqualityComparer<T>.Default;
        if (target.SequenceEqual(desired, comparer)) return;
        var keep = new HashSet<T>(desired, comparer);
        for (int i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (int i = 0; i < desired.Length; i++)
        {
            if (i < target.Count && comparer.Equals(target[i], desired[i])) continue;
            int existing = target.IndexOf(desired[i]);
            if (existing >= i) target.Move(existing, i);
            else target.Insert(i, desired[i]);
        }
        while (target.Count > desired.Length) target.RemoveAt(target.Count - 1);
    }
}
