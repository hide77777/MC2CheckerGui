namespace MC2CheckerGui.Models;

/// <summary>選択対象ノード項目。</summary>
public sealed class NodeItem(int index, string name, bool isSelected) : ObservableObject
{
    private bool _isSelected = isSelected;
    private bool _hasIpv4;
    private bool _hasIpv6;

    public int Index { get; } = index;
    public string Name { get; } = name;
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }
    public bool HasIpv4 { get => _hasIpv4; set => SetField(ref _hasIpv4, value); }
    public bool HasIpv6 { get => _hasIpv6; set => SetField(ref _hasIpv6, value); }
}

