using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>
/// Favorite folders: a few kept at the top of the Bookmarks page, each in its own colour, always there to open with one
/// click; every other folder stays on the carousel. Made and unmade from a folder's menu (right-click).
/// </summary>
internal sealed partial class BookmarksView
{
    private const string FAVORITE_CLASS = "favoriteChip";
    private const string OPEN_CLASS = "open";
    private const double FAVORITE_NAME_MAX_WIDTH = 140;
    private const double FAVORITE_ICON_SIZE = 12;

    private readonly WrapPanel _favoritesBar = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };

    /// <summary>
    /// The favorites row. Docked along the top or bottom the window shows it in the middle of its title bar, so it never
    /// pushes the page down; in a narrower window there's no room there, and it sits above the carousel instead.
    /// </summary>
    public Control FavoritesStrip => _favoritesBar;

    /// <summary>Puts the favorite folders (of those the type filter shows) at the top, in their colours.</summary>
    private void BuildFavorites(IReadOnlyList<BookmarkFolder> visible)
    {
        _favoritesBar.Children.Clear();
        var all = Folders.ToList();
        foreach (var folder in visible.Where(folder => folder.IsFavorite))
        {
            _favoritesBar.Children.Add(FavoriteChip(folder, FolderBrush(all.IndexOf(folder))));
        }

        _favoritesBar.IsVisible = _favoritesBar.Children.Count > 0;
        if (_favoritesBar.IsVisible)
        {
            // How many of the allowed favorites are used, so a full bar needs no explaining in the menu.
            var used = all.Count(folder => folder.IsFavorite);
            var counter = new TextBlock
            {
                Text = $"{used}/{AppConstants.MAX_FAVORITE_FOLDERS}",
                Opacity = 0.55,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            };
            ToolTip.SetTip(counter, $"{used} of {AppConstants.MAX_FAVORITE_FOLDERS} favorites used");
            _favoritesBar.Children.Add(counter);
        }
    }

    private Button FavoriteChip(BookmarkFolder folder, IBrush brush)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (this.TryFindResource("IconStar", out var icon) && icon is Geometry star)
        {
            content.Children.Add(new PathIcon { Data = star, Width = FAVORITE_ICON_SIZE, Height = FAVORITE_ICON_SIZE });
        }

        content.Children.Add(new TextBlock { Text = folder.Name, MaxWidth = FAVORITE_NAME_MAX_WIDTH, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = folder.Items.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center });

        var chip = new Button { Content = content, Background = brush, Tag = folder.Id, Margin = new Thickness(3), RenderTransformOrigin = RelativePoint.Center };
        chip.Classes.Add("flat");
        chip.Classes.Add(FAVORITE_CLASS);
        ToolTip.SetTip(chip, $"{folder.Name} (favorite) · right-click for options");
        Avalonia.Automation.AutomationProperties.SetName(chip, $"Favorite {folder.Name}, {folder.Items.Count} items");
        chip.Click += (_, _) => OpenFavorite(folder.Id);
        chip.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            ShowFolderMenu(folder.Id, chip);
        };
        return chip;
    }

    /// <summary>Opens a favorite: its cards show, and the carousel's front folder is no longer the lit one.</summary>
    private void OpenFavorite(Guid folderId)
    {
        if (_folderFilter == folderId)
        {
            return;
        }

        _folderFilter = folderId;
        _cardEntryShift = new Vector(0, CARD_RISE_SHIFT_PX);
        ShowSelection();
        RefreshCards();
        FolderChanged?.Invoke(this, folderId);
    }

    /// <summary>Lights whichever is open: a favorite at the top, or the carousel's front folder.</summary>
    private void ShowSelection()
    {
        var favoriteOpen = false;
        foreach (var chip in _favoritesBar.Children.OfType<Button>())
        {
            var open = chip.Tag is Guid id && id == _folderFilter;
            chip.Classes.Set(OPEN_CLASS, open);
            favoriteOpen |= open;
        }

        FolderCarousel.FrontHighlighted = !favoriteOpen;
    }

    /// <summary>The menu's "Add to favorites" / "Remove from favorites".</summary>
    private MenuItem FavoriteMenuItem(BookmarkFolder folder)
    {
        var full = !folder.IsFavorite && Folders.Count(other => other.IsFavorite) >= AppConstants.MAX_FAVORITE_FOLDERS;
        var item = new MenuItem
        {
            Header = folder.IsFavorite ? "Remove from favorites"
                : "Add to favorites",
            IsEnabled = !full,
        };
        item.Click += (_, _) =>
        {
            var favorite = !folder.IsFavorite;
            if (_store.SetFavorite(folder.Id, favorite))
            {
                Reload();
                ShowToast(favorite ? $"★ {folder.Name} is a favorite" : $"{folder.Name} is back on the carousel");
            }
        };
        return item;
    }
}
