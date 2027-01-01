using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace SuzuEmojy.Windows.Controls;

internal interface ISelectionInput
{
    ModifierKeys Modifiers { get; }
}

internal static class SelectionInput
{
    internal static ModifierKeys Modifiers =>
        (System.Windows.Application.Current as ISelectionInput)?.Modifiers ?? Keyboard.Modifiers;
}

internal sealed class SelectionGesture<T>(Func<T, T, bool>? same = null)
{
    private T anchor = default!;
    private bool anchored;

    internal static bool Requested(ModifierKeys keys) => (keys & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;

    internal void Reset()
    {
        anchor = default!;
        anchored = false;
    }

    internal void Apply(HashSet<T> selected, IEnumerable<T> order, T item, ModifierKeys keys, bool single = false)
    {
        bool ctrl = (keys & ModifierKeys.Control) != 0;
        if (anchored && (keys & ModifierKeys.Shift) != 0)
        {
            // Use the filtered data order, including rows outside the realized viewport.
            var view = order as IReadOnlyList<T> ?? order.ToArray();
            var matches = same ?? selected.Comparer.Equals;
            int first = -1, last = -1;
            for (int i = 0; i < view.Count && (first < 0 || last < 0); i++)
            {
                if (matches(view[i], anchor)) first = i;
                if (matches(view[i], item)) last = i;
            }
            if (first >= 0 && last >= 0)
            {
                if (!ctrl) selected.Clear();
                for (int i = Math.Min(first, last); i <= Math.Max(first, last); i++) selected.Add(view[i]);
                return;
            }
        }
        if (single && !ctrl) selected.Clear();
        if (!selected.Add(item)) selected.Remove(item);
        anchor = item;
        anchored = true;
    }
}
