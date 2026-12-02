using Aether.Core.Playback;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Aether_App;

/// <summary>
/// File picker dialog and drag-and-drop file/folder intake. UI thread only.
/// </summary>
public sealed partial class MainPage
{
    private bool _dragging;
    private string? _dragPath;
    private string[] _dragFiles = [];
    private string[] _dragFolders = [];
    private bool _dragSupported;

    private void EnsureDropChrome()
    {
        if (DropScrim is null)
        {
            FindName(nameof(DropScrim));
        }
        if (DropOutline is null)
        {
            FindName(nameof(DropOutline));
        }
    }

    private async void OnOpenAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!IsOpenUrlShown)
        {
            await PickAndOpenAsync();
        }
    }

    private async void OnOpenFileClick(object sender, RoutedEventArgs e) => await PickAndOpenAsync();

    /// <summary>The one file picker, shared by Ctrl+O and both Open buttons.</summary>
    private async Task PickAndOpenAsync()
    {
        if (!IsEngineAvailable || _host is not Window window)
        {
            return;
        }

        // Pre-warm libmpv and the deferred render surface while the Windows file picker is open so playback begins immediately.
        StartEngineIfNeeded();
        EnsureVideoSurface();
        EnsureOsd();

        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        foreach (string extension in MediaFormats.Extensions)
        {
            picker.FileTypeFilter.Add(extension);
        }
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));

        _chrome.SetHold(ChromeHolds.Interaction, true);
        ApplyChrome();
        StorageFile? file;
        try
        {
            file = await picker.PickSingleFileAsync();
        }
        finally
        {
            _chrome.SetHold(ChromeHolds.Interaction, false);
            ApplyChrome();
        }
        if (file is not null && MediaFormats.IsSupported(file.Path))
        {
            Open(file.Path);
        }
    }

    // ---- Drag and drop (4.5) ----

    private async void OnDragEnter(object sender, DragEventArgs e)
    {
        if (ClipDrawer is { IsDraggingOut: true })
        {
            return; // a clip leaving the drawer is not a file to open
        }
        _dragging = true;
        _dragPath = null;
        _dragFiles = _dragFolders = [];
        _dragSupported = false;
        _chrome.SetHold(ChromeHolds.Interaction, true);
        ApplyChrome();
        Render();

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            _dragPath = items.FirstOrDefault()?.Path;
            _dragFiles = items.OfType<IStorageFile>().Select(f => f.Path).Where(MediaFormats.IsSupported).ToArray();
            _dragFolders = items.OfType<IStorageFolder>().Select(f => f.Path).Where(p => p.Length > 0).ToArray();
            _dragSupported = (_dragFiles.Length > 0 || _dragFolders.Length > 0) && IsEngineAvailable;
            if (_dragSupported)
            {
                StartEngineIfNeeded();
            }
            e.AcceptedOperation = _dragSupported ? DataPackageOperation.Copy : DataPackageOperation.None;
        }
        catch (Exception)
        {
            _dragSupported = false; // the source withdrew the data
        }
        finally
        {
            deferral.Complete();
        }
        if (_dragging)
        {
            Render();
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = _dragSupported ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.Caption = AppStrings.Get("Shell_DropCaption");
        e.DragUIOverride.IsCaptionVisible = _dragSupported;
        e.DragUIOverride.IsGlyphVisible = false;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => EndDrag();

    private void OnDrop(object sender, DragEventArgs e)
    {
        (bool supported, string[] files, string[] folders) = (_dragSupported, _dragFiles, _dragFolders);
        EndDrag();
        if (!supported)
        {
            return;
        }
        if (files is [string file] && folders.Length == 0)
        {
            Open(file);
        }
        else
        {
            OpenDropped(files, folders);
        }
    }

    private void EndDrag()
    {
        _dragging = false;
        _chrome.SetHold(ChromeHolds.Interaction, false);
        ApplyChrome();
        Render();
    }
}
