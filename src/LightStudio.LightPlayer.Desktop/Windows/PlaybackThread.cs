using LightMediaRenderer.Avalonia.Audio;

namespace LightStudio.LightPlayer.Desktop.Windows;

internal sealed class PlaybackThread(string name) : AudioPlaybackThread(name, "Audio.Windows");
