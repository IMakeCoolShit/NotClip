using NotClip.Platform;

namespace NotClip.UI;

/// <summary>Settings' "Ignore list" row: the count of apps NotClip leaves alone, and the page that lists them.</summary>
internal sealed partial class MainWindow
{
    private const string IGNORE_LIST_BUTTON_FORMAT = "{0} apps ›";

    private IgnoreListView? _ignoreListView;

    private void InitializeIgnoreList()
    {
        UpdateIgnoreListButton();
        IgnoreListButton.Click += (_, _) => ShowPage(WindowPage.IgnoreList);

        // The Settings segment is still lit on the ignore list page, so picking it again goes back.
        SettingsTab.Click += (_, _) =>
        {
            if (_page == WindowPage.IgnoreList)
            {
                ShowPage(WindowPage.Settings);
            }
        };
    }

    private void UpdateIgnoreListButton() =>
        IgnoreListButton.Content = string.Format(System.Globalization.CultureInfo.CurrentCulture, IGNORE_LIST_BUTTON_FORMAT,
            IgnoreList.Entries().Count(app => app.Ignored));

    /// <summary>Builds the ignore list page on first use, and reads the list again every time it's shown.</summary>
    private void EnsureIgnoreListView()
    {
        if (_settings is null)
        {
            return;
        }

        if (_ignoreListView is null)
        {
            var view = new IgnoreListView(_settings, _controller?.Thumbnails);
            view.BackRequested += (_, _) => ShowPage(WindowPage.Settings);
            view.Changed += (_, _) => UpdateIgnoreListButton();
            IgnoreListHost.Content = view;
            _ignoreListView = view;
        }

        _ignoreListView.Refresh();
    }
}
