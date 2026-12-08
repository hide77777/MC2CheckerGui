using System;
using System.Collections.Generic;

namespace MC2CheckerGui.Models;

/// <summary>ルーター側プロキシグループ情報。</summary>
public sealed class RouterProxyGroupItem : ObservableObject
{
    private string _currentNode = "";

    public string GroupName { get; set; } = "";
    public string GroupType { get; set; } = "";
    public List<string> AllNodes { get; set; } = [];
    public bool IsSelectable => string.Equals(GroupType, "Selector", StringComparison.OrdinalIgnoreCase);
    public string CurrentNode { get => _currentNode; set => SetField(ref _currentNode, value); }
}

