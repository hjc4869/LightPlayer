using LightMediaRenderer.Avalonia.Audio;

namespace LightStudio.LightPlayer.Desktop.Linux;

internal sealed class PlaybackThread(string name) : AudioPlaybackThread(name, "Audio.PulseAudio");
