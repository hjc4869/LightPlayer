using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LightMediaRenderer.Avalonia.Shaders;
using LightStudio.MediaLibraryCore.Database.Entities;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>Automatic, off, or one installed package in the video settings flyout.</summary>
public sealed class VideoShaderPackageOption(string? value, string title)
{
    public string? Value { get; } = value;

    public string Title { get; } = title;
}

/// <summary>
/// The video page's custom scaling filter: automatic, off, or one of the installed shader
/// packages, kept with each video.
/// </summary>
public sealed partial class VideoShaderPackageMenuViewModel : ViewModelBase, IDisposable
{
    private readonly VideoShaderPackageCatalog? shaderPackages;
    private readonly Func<DbVideoFile?> currentVideo;
    private readonly Action saveShaderPackagePreference;
    private bool isShaderPackageLoaded;
    private bool disposed;

    [ObservableProperty]
    private string? shaderPackageOverride;

    [ObservableProperty]
    private VideoShaderPackageOption selectedShaderPackage = null!;

    /// <param name="shaderPackages">The installed packages, or null where none can be installed.</param>
    /// <param name="currentVideo">The video on screen, whose resolution the package titles are worded for.</param>
    /// <param name="saveShaderPackagePreference">Keeps <see cref="ShaderPackageOverride"/> with the video on screen.</param>
    internal VideoShaderPackageMenuViewModel(
        VideoShaderPackageCatalog? shaderPackages,
        Func<DbVideoFile?> currentVideo,
        Action saveShaderPackagePreference)
    {
        this.shaderPackages = shaderPackages;
        this.currentVideo = currentVideo;
        this.saveShaderPackagePreference = saveShaderPackagePreference;
        RebuildShaderPackageOptions(video: null, selectedOverride: null);
        if (shaderPackages is not null)
            shaderPackages.Changed += OnShaderPackagesChanged;
    }

    public IReadOnlyList<VideoShaderPackageOption> ShaderPackageOptions { get; private set; } = [];

    public bool HasShaderPackageChoices => ShaderPackageOptions.Count > 2;

    public string ShaderPackageHeader =>
        Localized("VideoPlayer_ScalingFilter", "Custom scaling filter");

    /// <summary>Selects the package a video was last watched with, or the automatic entry when it is no longer installed.</summary>
    public void ApplyShaderPackageOverride(DbVideoFile video, string? savedOverride)
    {
        bool installed = string.IsNullOrEmpty(savedOverride) ||
            string.Equals(savedOverride, VideoShaderPackageCatalog.DisabledOverride, StringComparison.Ordinal) ||
            shaderPackages?.Packages.Any(package => package.Id == savedOverride) == true;
        RebuildShaderPackageOptions(video, installed ? savedOverride : null);
    }

    public void RebuildShaderPackageOptions(DbVideoFile? video, string? selectedOverride)
    {
        isShaderPackageLoaded = false;
        int sourceResolution = video is null ? 0 : Math.Min(video.Width, video.Height);
        var options = new List<VideoShaderPackageOption>
        {
            new(null, Localized("VideoPlayer_ScalingFilterAutomatic", "Automatic")),
            new(VideoShaderPackageCatalog.DisabledOverride, Localized("VideoPlayer_ScalingFilterOff", "Off")),
        };
        foreach (VideoShaderPackage package in shaderPackages?.Packages ?? [])
        {
            string title = package.Manifest.Name;
            if (!package.IsEnabled)
            {
                title += " " + Localized("VideoPlayer_ScalingFilterDisabledSuffix", "(disabled automatically)");
            }
            else if (sourceResolution > 0 &&
                package.MaximumSourceResolution > 0 &&
                sourceResolution > package.MaximumSourceResolution)
            {
                title += " " + Localized("VideoPlayer_ScalingFilterResolutionSuffix", "(above automatic limit)");
            }
            options.Add(new VideoShaderPackageOption(package.Id, title));
        }

        bool requestedPackageMissing = !string.IsNullOrEmpty(selectedOverride) &&
            !string.Equals(
                selectedOverride,
                VideoShaderPackageCatalog.DisabledOverride,
                StringComparison.Ordinal) &&
            options.All(option => !string.Equals(option.Value, selectedOverride, StringComparison.Ordinal));
        ShaderPackageOptions = options;
        OnPropertyChanged(nameof(ShaderPackageOptions));
        OnPropertyChanged(nameof(HasShaderPackageChoices));
        SelectedShaderPackage = options.FirstOrDefault(option =>
            string.Equals(option.Value, selectedOverride, StringComparison.Ordinal)) ?? options[0];
        ShaderPackageOverride = SelectedShaderPackage.Value;
        isShaderPackageLoaded = true;
        OnPropertyChanged(nameof(ShaderPackageOverride));
        if (requestedPackageMissing)
            saveShaderPackagePreference();
    }

    public void Dispose()
    {
        disposed = true;
        if (shaderPackages is not null)
            shaderPackages.Changed -= OnShaderPackagesChanged;
    }

    private void OnShaderPackagesChanged(object? sender, EventArgs eventArgs)
    {
        // A change raised off the UI thread can arrive after the page is gone.
        void Rebuild()
        {
            if (!disposed)
                RebuildShaderPackageOptions(currentVideo(), ShaderPackageOverride);
        }

        if (Dispatcher.UIThread.CheckAccess())
            Rebuild();
        else
            Dispatcher.UIThread.Post(Rebuild);
    }

    partial void OnSelectedShaderPackageChanged(VideoShaderPackageOption value)
    {
        if (!isShaderPackageLoaded)
            return;

        ShaderPackageOverride = value.Value;
        saveShaderPackagePreference();
    }
}
