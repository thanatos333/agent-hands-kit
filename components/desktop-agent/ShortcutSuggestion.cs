namespace DesktopAgent;

// Match a complete request. No desktop access or action dispatch.
internal static class ShortcutSuggestion
{
    internal static string? Match(string text)
    {
        if (text.Length is 0 or > 96 || text.Any(char.IsControl)) return null;
        string phrase = text.Trim(' ').ToLowerInvariant();
        if (phrase.EndsWith('。') || phrase.EndsWith('.')) phrase = phrase[..^1];
        // Only remove a fixed courtesy phrase at the boundary. Never search
        // for a command substring inside a longer or conditional sentence.
        if (phrase.StartsWith("please ", StringComparison.Ordinal)) phrase = phrase[7..];
        else if (phrase.EndsWith(" please", StringComparison.Ordinal)) phrase = phrase[..^7];
        else if (phrase.EndsWith("してください", StringComparison.Ordinal)) phrase = phrase[..^6];
        return phrase switch
        {
            "新しいタブ" or "新しいタブを開いて" or "new tab" or "open a new tab" => "ctrl+t",
            "次のタブ" or "次のタブに移動" or "next tab" or "switch to the next tab" or "go to the next tab" => "ctrl+tab",
            "前のタブ" or "前のタブに移動" or "previous tab" or "switch to the previous tab" or "go to the previous tab" => "ctrl+shift+tab",
            "ページ内検索" or "ページ内を検索" or "find" or "find on this page" => "ctrl+f",
            "すべて選択" or "全選択" or "select all" => "ctrl+a",
            "元に戻す" or "元に戻して" or "undo" => "ctrl+z",
            "ページの先頭" or "scroll to top" => "home",
            "ページの末尾" or "scroll to bottom" => "end",
            "上に1ページ" or "page up" => "pageup",
            "下に1ページ" or "page down" => "pagedown",
            _ => null
        };
    }
}
