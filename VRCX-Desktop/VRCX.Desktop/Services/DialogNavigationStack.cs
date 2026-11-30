using System;
using System.Collections.Generic;
using System.Linq;
using VRCX.Desktop.Models;

namespace VRCX.Desktop.Services;

/// <summary>
/// Pure testable navigation stack model reproducing VRCX Web `MainDialogContainer.vue`:
/// - Multi-type stack across User / World / Avatar / Group / PreviousInstancesList / PreviousInstancesInfo
/// - Collapses leading breadcrumbs into an overflow dropdown menu once stack exceeds 5 entries
/// - Supports back navigation, direct jump, duplicate-head suppression, and cascade group tracking
/// </summary>
public sealed class DialogNavigationStack
{
    public const int MaxInlineBreadcrumbs = 5;

    private readonly List<DialogNavEntry> _entries = new();
    private readonly Dictionary<string, List<Action>> _cascadeClosers = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<DialogNavEntry> Entries => _entries;
    public DialogNavEntry? Current => _entries.Count > 0 ? _entries[^1] : null;
    public bool CanGoBack => _entries.Count > 1;
    public bool HasOverflowBreadcrumbs => _entries.Count > MaxInlineBreadcrumbs;

    public event Action? StackChanged;

    public void PushOrActivate(DialogNavEntry entry)
    {
        if (entry == null) throw new ArgumentNullException(nameof(entry));
        if (_entries.Count > 0)
        {
            DialogNavEntry cur = _entries[^1];
            if (cur.Kind == entry.Kind &&
                string.Equals(cur.TargetId, entry.TargetId, StringComparison.OrdinalIgnoreCase) &&
                cur.HistoryMode == entry.HistoryMode)
            {
                _entries[^1] = entry;
                StackChanged?.Invoke();
                return;
            }
        }

        _entries.Add(entry);
        StackChanged?.Invoke();
    }

    public void ResetWith(DialogNavEntry entry)
    {
        _entries.Clear();
        _entries.Add(entry);
        StackChanged?.Invoke();
    }

    public bool GoBack()
    {
        if (_entries.Count <= 1) return false;
        _entries.RemoveAt(_entries.Count - 1);
        StackChanged?.Invoke();
        return true;
    }

    public bool JumpToIndex(int index)
    {
        if (index < 0 || index >= _entries.Count) return false;
        if (index == _entries.Count - 1) return true;
        _entries.RemoveRange(index + 1, _entries.Count - (index + 1));
        StackChanged?.Invoke();
        return true;
    }

    public void Clear()
    {
        _entries.Clear();
        StackChanged?.Invoke();
    }

    /// <summary>
    /// Splits breadcrumbs matching Web MainDialogContainer:
    /// when total <= 5, all entries are shown inline and Overflow is empty;
    /// when total > 5, leading `entries[0..count-4]` are collapsed into the `…` dropdown menu
    /// and the newest 4 entries remain visible inline.
    /// </summary>
    public (IReadOnlyList<BreadcrumbChipItem> OverflowItems, IReadOnlyList<BreadcrumbChipItem> InlineItems) GetBreadcrumbs()
    {
        if (_entries.Count == 0)
        {
            return (Array.Empty<BreadcrumbChipItem>(), Array.Empty<BreadcrumbChipItem>());
        }

        var all = new List<BreadcrumbChipItem>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
        {
            all.Add(new BreadcrumbChipItem(
                i,
                _entries[i].Kind,
                _entries[i].TargetId,
                string.IsNullOrWhiteSpace(_entries[i].Label) ? _entries[i].TargetId : _entries[i].Label,
                i == _entries.Count - 1));
        }

        if (all.Count <= MaxInlineBreadcrumbs)
        {
            return (Array.Empty<BreadcrumbChipItem>(), all);
        }

        int splitIdx = all.Count - (MaxInlineBreadcrumbs - 1);
        return (all.Take(splitIdx).ToList(), all.Skip(splitIdx).ToList());
    }

    public IDisposable RegisterCascadeMember(string groupKey, Action closeAction)
    {
        if (string.IsNullOrWhiteSpace(groupKey) || closeAction == null)
        {
            return NoopDisposable.Instance;
        }
        lock (_cascadeClosers)
        {
            if (!_cascadeClosers.TryGetValue(groupKey, out List<Action>? list))
            {
                list = new List<Action>();
                _cascadeClosers[groupKey] = list;
            }
            list.Add(closeAction);
        }
        return new CascadeRegistration(() =>
        {
            lock (_cascadeClosers)
            {
                if (_cascadeClosers.TryGetValue(groupKey, out List<Action>? list))
                {
                    list.Remove(closeAction);
                    if (list.Count == 0) _cascadeClosers.Remove(groupKey);
                }
            }
        });
    }

    public int CloseCascadeGroup(string groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey)) return 0;
        List<Action> toClose;
        lock (_cascadeClosers)
        {
            if (!_cascadeClosers.TryGetValue(groupKey, out List<Action>? list) || list.Count == 0)
            {
                return 0;
            }
            toClose = new List<Action>(list);
            list.Clear();
            _cascadeClosers.Remove(groupKey);
        }

        int closed = 0;
        for (int i = toClose.Count - 1; i >= 0; i--)
        {
            try
            {
                toClose[i]();
                closed++;
            }
            catch
            {
                // Ignore window-already-closed edge races during cascade teardown
            }
        }
        return closed;
    }

    private sealed class CascadeRegistration(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => System.Threading.Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
