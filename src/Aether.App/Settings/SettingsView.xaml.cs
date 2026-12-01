using Aether_App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;

namespace Aether_App.Settings;

public sealed partial class SettingsView : UserControl
{
    // Set while the list and the picker are being synced, so the second SelectionChanged doesn't re-navigate.
    private bool _syncing;
    private ChromeFader? _fader;

    public SettingsView()
    {
        InitializeComponent();
        string settingsLabel = AppStrings.Get("Settings_Title");
        AutomationProperties.SetName(SectionList, settingsLabel);
        AutomationProperties.SetName(SectionPicker, settingsLabel);
        ContentScroller.SizeChanged += (_, _) => SyncContentWidth();
        ContentScroller.Loaded += (_, _) => SyncContentWidth();
        SectionList.ItemsSource = SettingsSection.All;
        SectionPicker.ItemsSource = SettingsSection.All;
        Show(SettingsSection.All[0]);
    }

    public void FocusInitialControl()
    {
        if (SectionList.Visibility == Visibility.Visible)
        {
            if (SectionList.SelectedItem is not null
                && SectionList.ContainerFromItem(SectionList.SelectedItem) is Control container)
            {
                container.Focus(FocusState.Programmatic);
                return;
            }
            SectionList.Focus(FocusState.Programmatic);
        }
        else if (SectionPicker.Visibility == Visibility.Visible)
        {
            SectionPicker.Focus(FocusState.Programmatic);
        }
    }

    private void OnSectionContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is SettingsSection section && args.ItemContainer is not null)
        {
            AutomationProperties.SetName(args.ItemContainer, section.Title);
        }
    }

    private void SyncContentWidth()
    {
        double width = ContentScroller.ViewportWidth > 0 ? ContentScroller.ViewportWidth : ContentScroller.ActualWidth;
        if (width > 0 && Math.Abs(ContentHost.Width - width) > 0.5)
        {
            ContentHost.Width = width;
        }
    }

    public void Show(SettingsSection section)
    {
        _syncing = true;
        SectionList.SelectedItem = section;
        SectionPicker.SelectedItem = section;
        _syncing = false;

        PageTitle.Text = section.Title;
        if (ContentFrame.CurrentSourcePageType != section.PageType)
        {
            ContentFrame.Navigate(section.PageType, null, new SuppressNavigationTransitionInfo());
            // Screen readers announce the page root by this name; the visible title above is a separate element.
            AutomationProperties.SetName((DependencyObject)ContentFrame.Content, section.Title);
            ContentScroller.ChangeView(null, 0, null, disableAnimation: true);
            if (IsLoaded)
            {
                // The new section rises in with its title, like every other entrance; the first one comes in with Settings.
                _fader ??= ChromeFader.ForElement(this);
                ElementCompositionPreview.GetElementVisual(ContentPanel).Opacity = 0;
                _fader.Reveal(ContentPanel, true);
                _fader.Slide(ContentPanel, true, ChromeFader.FromBelow);
            }
        }
    }

    private void OnSectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || ((Selector)sender).SelectedItem is not SettingsSection section)
        {
            return;
        }

        Show(section);
    }
}
