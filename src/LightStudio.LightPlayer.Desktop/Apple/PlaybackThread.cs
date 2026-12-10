using LightMediaRenderer.Avalonia.Audio;

namespace LightStudio.LightPlayer.Desktop.Apple;

internal sealed class PlaybackThread(string name) : AudioPlaybackThread(name, "Audio.CoreAudio");
