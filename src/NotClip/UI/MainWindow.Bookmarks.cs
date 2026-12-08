using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>The ★ save-to-folder menu on history rows, and the bookmark count on the switch.</summary>
internal sealed partial class MainWindow
{
    private const int MAX_FOLDER_NAME_LENGTH = 40;
    private const double NEW_FOLDER_BOX_WIDTH = 240;
    private static readonly TimeSpan _toastDuration = TimeSpan.FromSeconds(2.5);

    private DispatcherTimer? _toastTimer;

    private bool IsBookmarked(ClipboardSnapshot snapshot) => _bookmarks?.FoldersContaining(snapshot.Signature).Count > 0;

    private void InitializeBookmarks(BookmarkStore bookmarks)
    {
        _toastTimer = new DispatcherTimer(_toastDuration, DispatcherPriority.Background, (_, _) => HideToast());
        InitializePages();
        bookmarks.Changed += (_, _) =>
        {
            RefreshBookmarkCount();
            RefreshHistory(); // Stars and "★ folder" labels on history rows.
        };

        RefreshBookmarkCount();
    }

    private void RefreshBookmarkCount() => BookmarkCountText.Text = _bookmarks?.TotalCount.ToString() ?? string.Empty;

    /// <summary>Folder menu for the ★ on a history row.</summary>
    private void ShowSaveToFolderMenu(Control anchor, ClipboardSnapshot snapshot)
    {
        if (_bookmarks is null)
        {
            return;
        }

        var menu = new MenuFlyout();
        foreach (var folder in _bookmarks.Folders)
        {
            var target = folder;
            var item = new MenuItem { Header = $"Save to “{folder.Name}”" };
            item.Click += (_, _) => SaveBookmark(target, snapshot);
            menu.Items.Add(item);
        }

        if (_bookmarks.Folders.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        var create = new MenuItem { Header = "New folder…" };
        create.Click += (_, _) => Dispatcher.UIThread.Post(() => ShowNewFolderFlyout(anchor, snapshot));
        menu.Items.Add(create);
        menu.ShowAt(anchor);
    }

    /// <summary>A small name box next to the ★: Enter creates the folder and saves the item into it.</summary>
    private void ShowNewFolderFlyout(Control anchor, ClipboardSnapshot snapshot)
    {
        var nameBox = new TextBox { Watermark = "Folder name, e.g. Regex", MaxLength = MAX_FOLDER_NAME_LENGTH, Width = NEW_FOLDER_BOX_WIDTH };
        nameBox.Classes.Add("search");
        var createButton = new Button { Content = "Create", VerticalAlignment = VerticalAlignment.Center };
        createButton.Classes.Add("flat");
        createButton.Classes.Add("ghost");

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(nameBox);
        row.Children.Add(createButton);
        var flyout = new Flyout { Content = row, Placement = PlacementMode.BottomEdgeAlignedRight };

        void Commit()
        {
            if (_bookmarks is null || string.IsNullOrWhiteSpace(nameBox.Text))
            {
                return;
            }

            flyout.Hide();
            if (_bookmarks.CreateFolder(nameBox.Text) is { } created)
            {
                SaveBookmark(created, snapshot);
            }
            else
            {
                ShowToast($"You can have up to {AppConstants.MAX_BOOKMARK_FOLDERS} folders.");
            }
        }

        createButton.Click += (_, _) => Commit();
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Commit();
            }
        };
        flyout.Opened += (_, _) => Dispatcher.UIThread.Post(() => nameBox.Focus(), DispatcherPriority.Loaded);
        flyout.ShowAt(anchor);
    }

    private void SaveBookmark(BookmarkFolder folder, ClipboardSnapshot snapshot)
    {
        if (_bookmarks is null)
        {
            return;
        }

        ShowToast(_bookmarks.Add(folder.Id, snapshot)
            ? $"★ Saved to “{folder.Name}”"
            : $"“{folder.Name}” is full ({AppConstants.MAX_BOOKMARKS_PER_FOLDER} items).");
    }

    private void ShowToast(string message)
    {
        FooterNote.Text = message;
        _toastTimer?.Stop();
        _toastTimer?.Start();
    }

    private void HideToast()
    {
        _toastTimer?.Stop();
        FooterNote.Text = PlatformNote() ?? "Closing this window keeps NotClip running in the tray.";
    }
}
