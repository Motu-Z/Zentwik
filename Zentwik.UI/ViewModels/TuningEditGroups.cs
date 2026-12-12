using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Zentwik.UI.ViewModels;

/// <summary>
/// 调校页的一组可编辑值。基线 = 上一次「已生效」的值，「取消」就是退回它。
/// CO / FMax / 功耗墙各一组，判脏与回滚都走同一套，不再各写一份。
/// </summary>
internal interface ITuningEditGroup
{
    /// <summary>当前值是否已偏离基线。</summary>
    bool IsDirty { get; }

    /// <summary>把当前值记成基线。</summary>
    void Capture();

    /// <summary>退回基线。</summary>
    void Restore();
}

/// <summary>逐核偏移。</summary>
internal sealed class CoreMarginGroup : ITuningEditGroup
{
    private readonly ObservableCollection<CoreMarginItem> _items;
    private int[] _baseline = Array.Empty<int>();

    public CoreMarginGroup(ObservableCollection<CoreMarginItem> items) => _items = items;

    public bool IsDirty
        => !_items.Select(item => item.PayloadValue()).SequenceEqual(_baseline);

    public void Capture()
        => _baseline = _items.Select(item => item.PayloadValue()).ToArray();

    public void Restore()
    {
        for (int i = 0; i < _items.Count && i < _baseline.Length; i++)
            _items[i].Restore(_baseline[i]);
    }
}

/// <summary>单个整数项（当前用于 FMax）。</summary>
internal sealed class IntValueGroup : ITuningEditGroup
{
    private readonly Func<int> _read;
    private readonly Action<int> _write;
    private int _baseline;

    public IntValueGroup(Func<int> read, Action<int> write)
    {
        _read = read;
        _write = write;
    }

    public bool IsDirty => _read() != _baseline;

    public void Capture() => _baseline = _read();

    public void Restore() => _write(_baseline);
}

/// <summary>功耗墙四字段：短时 / 长时 / 持续电流 / 峰值电流。</summary>
internal sealed class PowerLimitGroup : ITuningEditGroup
{
    private readonly IReadOnlyList<TuningNumericField> _fields;
    private int[] _values = new int[4];
    private bool[] _follow = new bool[4];

    public PowerLimitGroup(IReadOnlyList<TuningNumericField> fields) => _fields = fields;

    public bool IsDirty
    {
        get
        {
            for (int i = 0; i < _fields.Count && i < 4; i++)
            {
                if (_fields[i].FollowSystem != _follow[i] || _fields[i].Value != _values[i])
                    return true;
            }

            return false;
        }
    }

    public void Capture()
    {
        for (int i = 0; i < _fields.Count && i < 4; i++)
        {
            _values[i] = _fields[i].Value;
            _follow[i] = _fields[i].FollowSystem;
        }
    }

    public void Restore()
    {
        for (int i = 0; i < _fields.Count && i < 4; i++)
        {
            _fields[i].FollowSystem = _follow[i];
            _fields[i].SetSilently(_values[i]);
        }
    }
}
