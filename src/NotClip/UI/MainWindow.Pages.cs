using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>The pages of NotClip's window, in the order their segments sit in the switch.</summary>
internal enum WindowPage
{
    Bookmarks,
    Settings,
    Tools,

    /// <summary>Opened from Settings, not the switch: Settings stays lit while it's shown.</summary>
    IgnoreList,
}

/// <summary>
/// One window, three pages: the Bookmarks | Settings | Tools switch in the title bar swaps what's shown in place,
/// with a highlight that glides between segments and a short slide-and-fade of the content.
/// </summary>
internal sealed partial class MainWindow
{
    private const double PAGE_SHIFT_PX = 14;
    private const double TITLE_CENTER_GAP = 16;
    private static readonly TimeSpan _pageSwapDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan _thumbGlideDuration = TimeSpan.FromMilliseconds(260);

    private BookmarksView? _bookmarksView;
    private ToolsView? _toolsView;
    private Guid? _bookmarkFolder;
    private BookmarkFolderKind? _bookmarkKindFilter;
    private WindowPage _page = WindowPage.Settings;
    private Action? _cancelPageSwap;
    private Action? _cancelThumbGlide;
    private bool _syncingSwitch;

    /// <summary>The Bookmarks page is on screen, so a paste into this window goes into its front folder.</summary>
    public bool IsShowingBookmarks => IsVisible && _page == WindowPage.Bookmarks;

    /// <summary>The bookmarks page while it's on screen.</summary>
    public BookmarksView? ActiveBookmarks => IsShowingBookmarks ? _bookmarksView : null;

    /// <summary>Shows the window on its Bookmarks page (from the tray, the picker or the switch).</summary>
    public void ShowBookmarks()
    {
        ShowDocked();
        ShowPage(WindowPage.Bookmarks);
    }

    /// <summary>Shows the window on its Settings page.</summary>
    public void ShowSettings()
    {
        ShowDocked();
        ShowPage(WindowPage.Settings);
    }

    private void InitializePages()
    {
        BookmarksTab.IsCheckedChanged += (_, _) => OnSwitchPicked(BookmarksTab, WindowPage.Bookmarks);
        SettingsTab.IsCheckedChanged += (_, _) => OnSwitchPicked(SettingsTab, WindowPage.Settings);
        ToolsTab.IsCheckedChanged += (_, _) => OnSwitchPicked(ToolsTab, WindowPage.Tools);

        // Keep the highlight sized to its segment (the bookmark count changes its width).
        BookmarksTab.SizeChanged += (_, _) => GlideThumb(animate: false);
        SettingsTab.SizeChanged += (_, _) => GlideThumb(animate: false);
        ToolsTab.SizeChanged += (_, _) => GlideThumb(animate: false);
    }

    private void OnSwitchPicked(RadioButton segment, WindowPage page)
    {
        if (_syncingSwitch || segment.IsChecked != true)
        {
            return;
        }

        if (page == WindowPage.Bookmarks && _controller is not null)
        {
            _controller.OpenBookmarks(); // Picked here, not from a paste: cards copy rather than paste.
        }
        else
        {
            ShowPage(page);
        }
    }

    private void ShowPage(WindowPage page)
    {
        _syncingSwitch = true;
        try
        {
            BookmarksTab.IsChecked = page == WindowPage.Bookmarks;
            SettingsTab.IsChecked = page is WindowPage.Settings or WindowPage.IgnoreList;
            ToolsTab.IsChecked = page == WindowPage.Tools;
        }
        finally
        {
            _syncingSwitch = false;
        }

        // On top while bookmarks are shown, so picking a card for another app doesn't bury the window.
        Topmost = page == WindowPage.Bookmarks;
        TitleCenter.IsVisible = page == WindowPage.Bookmarks;
        if (page == WindowPage.Bookmarks)
        {
            EnsureBookmarksView();
            _bookmarksView!.Present();
        }
        else if (page == WindowPage.Tools)
        {
            EnsureToolsView();
        }
        else if (page == WindowPage.IgnoreList)
        {
            EnsureIgnoreListView();
        }

        if (page == _page)
        {
            return;
        }

        var previous = _page;
        _page = page;
        GlideThumb(animate: true);
        SwapPages(previous, page);
        if (page == WindowPage.Settings)
        {
            RefreshHistory();
        }
    }

    /// <summary>The outgoing page vanishes; the incoming one slides in from the side its segment sits on.</summary>
    private void SwapPages(WindowPage from, WindowPage to)
    {
        Control PageOf(WindowPage page) => page switch
        {
            WindowPage.Bookmarks => BookmarksHost,
            WindowPage.Tools => ToolsHost,
            WindowPage.IgnoreList => IgnoreListHost,
            _ => LayoutRoot,
        };

        var outgoing = PageOf(from);
        var incoming = PageOf(to);
        _cancelPageSwap?.Invoke();
        outgoing.IsVisible = false;
        outgoing.Opacity = 1;
        outgoing.RenderTransform = null;

        var direction = to < from ? -1 : 1; // From the side the new segment sits on.
        var shift = new TranslateTransform(direction * PAGE_SHIFT_PX, 0);
        incoming.RenderTransform = shift;
        incoming.Opacity = 0;
        incoming.IsVisible = true;
        _cancelPageSwap = Tween.Run(_pageSwapDuration, Tween.EaseOutCubic, t =>
        {
            incoming.Opacity = t;
            shift.X = direction * PAGE_SHIFT_PX * (1 - t);
        });
    }

    private RadioButton SegmentOf(WindowPage page) => page switch
    {
        WindowPage.Bookmarks => BookmarksTab,
        WindowPage.Tools => ToolsTab,
        _ => SettingsTab,
    };

    /// <summary>Moves the switch's highlight under the selected segment.</summary>
    private void GlideThumb(bool animate)
    {
        var target = SegmentOf(_page).Bounds;
        if (target.Width <= 0)
        {
            return; // Not laid out yet; SizeChanged calls back once it is.
        }

        _cancelThumbGlide?.Invoke();
        SwitchThumb.Height = target.Height;
        var fromX = SwitchThumb.Margin.Left;
        var fromWidth = double.IsNaN(SwitchThumb.Width) ? target.Width : SwitchThumb.Width;
        if (!animate || !IsVisible)
        {
            SwitchThumb.Margin = new Thickness(target.X, 0, 0, 0);
            SwitchThumb.Width = target.Width;
            return;
        }

        _cancelThumbGlide = Tween.Run(_thumbGlideDuration, Tween.EaseOutQuint, t =>
        {
            SwitchThumb.Margin = new Thickness(Tween.Lerp(fromX, target.X, t), 0, 0, 0);
            SwitchThumb.Width = Tween.Lerp(fromWidth, target.Width, t);
        });
    }

    /// <summary>
    /// Keeps the favorites in the title bar centred on the window yet clear of the tabs on the left and the buttons on
    /// the right: as wide as the room left once the wider side is kept free on both; past that they scroll.
    /// </summary>
    private void FitTitleCenter()
    {
        var width = TitleBar.Bounds.Width;
        if (width <= 0)
        {
            return;
        }

        var side = Math.Max(ModeSwitch.Bounds.Right, width - HideButton.Bounds.Left) + TITLE_CENTER_GAP;
        var room = Math.Max(width - (2 * side), 0);
        if (Math.Abs(TitleCenter.MaxWidth - room) > 1)
        {
            TitleCenter.MaxWidth = room;
        }
    }

    /// <summary>Builds the bookmarks page, or rebuilds it when the dock flips between a row of cards and a column.</summary>
    private void EnsureBookmarksView()
    {
        if (_controller is not { } controller || _bookmarks is null)
        {
            return;
        }

        var horizontal = controller.Dock is DockPosition.Top or DockPosition.Bottom;
        if (_bookmarksView?.IsHorizontal == horizontal)
        {
            return;
        }

        var view = new BookmarksView(_bookmarks, horizontal, _bookmarkFolder, _bookmarkKindFilter, controller.Snapshots, controller.Thumbnails);
        view.FolderChanged += (_, folderId) => _bookmarkFolder = folderId;
        view.KindFilterChanged += (_, kind) => _bookmarkKindFilter = kind;
        view.ItemChosen += async (_, snapshot) =>
        {
            switch (await controller.ChooseBookmarkAsync(snapshot))
            {
                case BookmarkUse.Copied:
                    view.ShowToast("✓ Copied to the clipboard");
                    break;
                case BookmarkUse.Failed:
                    view.ShowToast("Couldn't paste there: the app may be closed or running as admin");
                    break;
            }
        };
        view.CloseRequested += (_, _) => Hide();
        view.HistoryRequested += (_, _) => ShowPage(WindowPage.Settings);
        BookmarksHost.Content = view;
        TitleCenter.Content = horizontal ? view.FavoritesStrip : null; // Otherwise the page shows them itself.
        _bookmarksView = view;
    }

    /// <summary>Builds the Tools page on first use.</summary>
    private void EnsureToolsView()
    {
        if (_toolsView is not null || _settings is null || _controller is null)
        {
            return;
        }

        var view = new ToolsView(_settings, this, _controller);
        ToolsHost.Content = view;
        _toolsView = view;
    }

    /// <summary>After a dock change: re-lay out the pages for a row (top/bottom) or a column.</summary>
    private void SyncBookmarksLayout()
    {
        if (_bookmarksView is null)
        {
            return;
        }

        // Only when the dock change rebuilt the view: every show and screen change snaps the window too, and presenting
        // then would pull focus out of the search box or a dialog and reset the scroll and selection.
        var before = _bookmarksView;
        EnsureBookmarksView();
        if (_page == WindowPage.Bookmarks && _bookmarksView != before)
        {
            Dispatcher.UIThread.Post(() => _bookmarksView?.Present(), DispatcherPriority.Loaded);
        }
    }
}
