using Luma.App.Services;
using Luma.Core.Library;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly ToggleButton _favoriteFilter = new();
    private readonly ComboBox _categoryFilter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _tagFilter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private string[] _categories = [];
    private string[] _tags = [];
    private bool _settingOrganizationFilters;

    private LibraryOrganizationFilter OrganizationFilter => new(_favoriteFilter.IsChecked == true,
        FilterValue(_categoryFilter, _categories), FilterValue(_tagFilter, _tags));

    // Index 0 means no restriction. Index 1 matches files without a category or tags.
    private static string? FilterValue(ComboBox box, string[] choices) => box.SelectedIndex switch
    {
        1 => "",
        >= 2 when box.SelectedIndex - 2 < choices.Length => choices[box.SelectedIndex - 2],
        _ => null
    };

    private void LocalizeOrganization()
    {
        if (LibraryOrganizeHost.Children.Count == 0)
        {
            LibraryOrganizeHost.ColumnSpacing = 8;
            LibraryOrganizeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            LibraryOrganizeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            LibraryOrganizeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_categoryFilter, 1);
            Grid.SetColumn(_tagFilter, 2);
            LibraryOrganizeHost.Children.Add(_favoriteFilter);
            LibraryOrganizeHost.Children.Add(_categoryFilter);
            LibraryOrganizeHost.Children.Add(_tagFilter);
            _favoriteFilter.Click += (_, _) => ApplyLibraryView(resetScroll: true);
            _categoryFilter.SelectionChanged += Changed;
            _tagFilter.SelectionChanged += Changed;
        }
        OrganizeBarButton.Label = UiCopy.T("org.title");
        LibrarySearch.PlaceholderText = UiCopy.T("org.search");
        AutomationProperties.SetName(LibrarySearch, LibrarySearch.PlaceholderText);
        _favoriteFilter.Content = "★ " + UiCopy.T("org.favorites");
        AutomationProperties.SetName(_favoriteFilter, UiCopy.T("org.favorites"));
        AutomationProperties.SetName(_categoryFilter, UiCopy.T("org.category"));
        AutomationProperties.SetName(_tagFilter, UiCopy.T("org.tags"));
        RefreshOrganizationFilters(false);

        void Changed(object sender, SelectionChangedEventArgs args)
        {
            if (!_settingOrganizationFilters) ApplyLibraryView(resetScroll: true);
        }
    }

    private void ResetOrganizationFilters()
    {
        _settingOrganizationFilters = true;
        try
        {
            _favoriteFilter.IsChecked = false;
            _categoryFilter.SelectedIndex = _tagFilter.SelectedIndex = 0;
        }
        finally { _settingOrganizationFilters = false; }
    }

    private void RefreshOrganizationFilters(bool switched)
    {
        if (switched) ResetOrganizationFilters();
        var selected = OrganizationFilter;
        _settingOrganizationFilters = true;
        try
        {
            _categories = Choices(_libraryItems.Select(item => item.Organization.Category));
            _tags = Choices(_libraryItems.SelectMany(item => item.Organization.Tags));
            SetChoices(_categoryFilter, _categories, selected.Category, "org.categories", "org.uncategorized");
            SetChoices(_tagFilter, _tags, selected.Tag, "org.allTags", "org.untagged");
        }
        finally { _settingOrganizationFilters = false; }

        static string[] Choices(IEnumerable<string> values) => values.Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

        static void SetChoices(ComboBox box, string[] values, string? selected, string allKey, string emptyKey)
        {
            string[] options = [UiCopy.T(allKey), UiCopy.T(emptyKey), .. values];
            if (box.ItemsSource is not string[] current || !current.SequenceEqual(options)) box.ItemsSource = options;
            var index = Array.FindIndex(values, value => string.Equals(value, selected, StringComparison.OrdinalIgnoreCase));
            box.SelectedIndex = selected == "" ? 1 : index < 0 ? 0 : index + 2;
        }
    }

    private async void Organize_Click(object sender, RoutedEventArgs e)
    {
        var selected = _librarySelection.Values.ToArray();
        if (selected.Length == 0 || selected.Any(entry => entry.Item.Missing || FileBusy(entry.Item.Path))) return;
        var folder = Settings.SaveFolder;
        var first = selected[0].Item;
        var batch = selected.Length > 1;
        var panel = new StackPanel { Spacing = 12 };
        var favorite = new CheckBox { Content = UiCopy.T("org.addFavorite"), IsChecked = first.Organization.Favorite };
        var favoriteMode = Mode("org.favorites", "org.addFavorite", "org.removeFavorite");
        var categoryMode = Mode("org.category", "org.setCategory", "org.clear");
        var tagMode = Mode("org.tags", "org.add", "org.remove", "org.replace", "org.clear");
        var category = new ComboBox
        {
            IsEditable = true, ItemsSource = _categories, Text = batch ? "" : first.Organization.Category,
            PlaceholderText = UiCopy.T("org.newCategory"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Header = batch ? null : UiCopy.T("org.category")
        };
        var tags = new TextBox
        {
            Text = batch ? "" : string.Join(", ", first.Organization.Tags),
            PlaceholderText = UiCopy.T("org.tagHint"), Header = batch ? null : UiCopy.T("org.tags")
        };
        AutomationProperties.SetName(category, UiCopy.T("org.category"));
        AutomationProperties.SetName(tags, UiCopy.T("org.tags"));
        panel.Children.Add(batch ? favoriteMode : favorite);
        if (batch) panel.Children.Add(categoryMode);
        panel.Children.Add(category);
        if (batch) panel.Children.Add(tagMode);
        panel.Children.Add(tags);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = batch ? UiCopy.Tf("org.edit", selected.Length) : first.Name,
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = UiCopy.T("org.save"), CloseButtonText = UiCopy.T("common.cancel")
        };
        if (batch)
        {
            categoryMode.SelectionChanged += (_, _) => UpdateFields();
            tagMode.SelectionChanged += (_, _) => UpdateFields();
            favoriteMode.SelectionChanged += (_, _) => UpdateFields();
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (categoryMode.SelectedIndex == 1 && string.IsNullOrWhiteSpace(category.Text))
                {
                    args.Cancel = true;
                    category.Focus(FocusState.Programmatic);
                }
            };
            tags.TextChanged += (_, _) => UpdateFields();
            UpdateFields();
        }
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || folder != Settings.SaveFolder) return;
            if (selected.Any(entry => FileBusy(entry.Item.Path))) return;
            bool? setFavorite = batch ? favoriteMode.SelectedIndex switch { 1 => true, 2 => false, _ => null } : favorite.IsChecked;
            var setCategory = !batch || categoryMode.SelectedIndex == 1 ? category.Text :
                categoryMode.SelectedIndex == 2 ? "" : null;
            var tagAction = !batch ? TagEdit.Replace : tagMode.SelectedIndex switch
            {
                1 => TagEdit.Add, 2 => TagEdit.Remove, 3 or 4 => TagEdit.Replace, _ => TagEdit.Keep
            };
            var change = new OrganizationEdit(setFavorite, setCategory, tagAction, tagMode.SelectedIndex == 4 ? "" : tags.Text);
            await Task.Run(() => LibraryOrganization.Update(folder, selected, change));
            if (_closed || folder != Settings.SaveFolder) return;
            foreach (var entry in selected) _libraryChanges.Add(entry.Item.Path);
            RefreshLibraryAsync(incremental: true);
            ShowBanner(UiCopy.Tf("org.saved", selected.Length), InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }

        void UpdateFields()
        {
            category.Visibility = categoryMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            tags.Visibility = tagMode.SelectedIndex is >= 1 and <= 3 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = (favoriteMode.SelectedIndex > 0 || categoryMode.SelectedIndex > 0 || tagMode.SelectedIndex > 0)
                && (tags.Visibility != Visibility.Visible || LibraryOrganization.ParseTags(tags.Text).Length > 0);
        }

        static ComboBox Mode(string header, params string[] modes) => new()
        {
            Header = UiCopy.T(header), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = modes.Prepend("org.keep").Select(UiCopy.T).ToArray(), SelectedIndex = 0
        };
    }
}
