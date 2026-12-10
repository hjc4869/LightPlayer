using LightMediaRenderer.Avalonia.Audio;

namespace LightStudio.LightPlayer.Android.Playback;

internal sealed class PlaybackThread(string name) : AudioPlaybackThread(name, "Audio.Android");
