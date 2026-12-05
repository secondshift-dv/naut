namespace Neuterradise.App.Media;

/// <summary>Page-local media selection with one primary item for Inspector navigation.</summary>
public sealed class MediaSelectionModel
{
    private Guid? _selectedMediaId;
    private Guid? _anchor;
    private readonly HashSet<Guid> _selected = [];

    public event EventHandler? Changed;
    public Guid? SelectedMediaId => _selectedMediaId;
    public int Count => _selected.Count;
    public bool IsSelected(Guid assetId) => _selected.Contains(assetId);

    public void SelectOnly(Guid assetId)
    {
        RequireNonEmpty(assetId);
        if (_selectedMediaId == assetId && _selected.Count == 1) return;
        _selected.Clear();
        _selected.Add(assetId);
        _anchor = _selectedMediaId = assetId;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Toggle(Guid assetId)
    {
        RequireNonEmpty(assetId);
        if (!_selected.Remove(assetId)) _selected.Add(assetId);
        _anchor = assetId;
        _selectedMediaId = _selected.Contains(assetId) ? assetId : _selected.Count == 0 ? null : _selected.First();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SelectRange(Guid assetId, IReadOnlyList<Guid> orderedIds)
    {
        RequireNonEmpty(assetId);
        var ids = orderedIds.ToArray();
        var target = Array.IndexOf(ids, assetId);
        var anchor = _anchor is { } id ? Array.IndexOf(ids, id) : -1;
        if (target < 0 || anchor < 0) { SelectOnly(assetId); return; }
        _selected.Clear();
        for (var index = Math.Min(anchor, target); index <= Math.Max(anchor, target); index++)
            _selected.Add(ids[index]);
        _selectedMediaId = assetId;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ReconcileTo(IReadOnlyCollection<Guid> currentContextMediaIds)
    {
        ArgumentNullException.ThrowIfNull(currentContextMediaIds);
        if (_anchor is { } anchor && !currentContextMediaIds.Contains(anchor)) _anchor = null;
        if (_selected.RemoveWhere(id => !currentContextMediaIds.Contains(id)) == 0) return;
        if (_selectedMediaId is not { } selected || !_selected.Contains(selected))
            _selectedMediaId = _selected.Count == 0 ? null : _selected.First();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        _anchor = null;
        if (_selected.Count == 0) return;
        _selected.Clear();
        _selectedMediaId = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void RequireNonEmpty(Guid assetId)
    {
        if (assetId == Guid.Empty)
            throw new ArgumentException("An Media id cannot be empty.", nameof(assetId));
    }
}
