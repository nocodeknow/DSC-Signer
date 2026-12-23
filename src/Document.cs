using Avalonia.Controls;
using Avalonia.Media;

namespace DscSigner;

/// <summary>One opened PDF. The signature goes at Page and Box, whichever page is being viewed.</summary>
sealed class Document(string path)
{
    public string Path => path;
    public string Name => System.IO.Path.GetFileName(path);
    public byte[] Hash = [];    // to notice if the file changes between checking and signing
    public int PageCount, Page, PlacesFound;
    public SignatureBox? Box;
    public string? Problem, SavedAs;
    public bool Refused;        // cannot be signed at all
    public bool Ready => !Refused && SavedAs is null && Box is not null;
    public bool NeedsBox => !Refused && SavedAs is null && Box is null;

    /// <summary>The user chose the place, so earlier results no longer apply.</summary>
    public void Place(int page, SignatureBox box) =>
        (Page, Box, PlacesFound, Problem, SavedAs) = (page, box, 0, null, null);

    // ---- Its row in the list ----

    readonly TextBlock _note = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    public ListBoxItem CreateRow()
    {
        var row = new ListBoxItem
        {
            Tag = this,
            Content = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = Name, TextTrimming = TextTrimming.CharacterEllipsis }, _note } },
        };
        ToolTip.SetTip(row, Path);
        UpdateRow();
        return row;
    }

    public string Note => _note.Text ?? "";

    public void UpdateRow() => (_note.Text, _note.Foreground) =
        SavedAs is not null ? ("✓ Signed", Brushes.DarkGreen)
        : Problem is not null ? (Problem, Brushes.Firebrick)
        : Box is null ? ("Needs a signature box", Brushes.Chocolate)
        : PlacesFound > 1 ? ($"Ready, page {Page + 1} only ({PlacesFound} places found)", Brushes.Chocolate)
        : ($"Ready, page {Page + 1}", (IBrush)Brushes.DimGray);
}
