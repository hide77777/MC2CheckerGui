namespace MC2CheckerGui.Models;

/// <summary>カラー絵文字対応ログ欄の 1 行データ。</summary>
public sealed class LogLineItem(string initialText) : ObservableObject
{
    public string BaseText { get; } = initialText;

    private string _text = initialText;
    public string Text { get => _text; set => SetField(ref _text, value); }
}

