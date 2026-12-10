using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;

namespace LightMediaRenderer.Avalonia.Rendering;

/// <summary>
/// Gives platform code a way onto the compositor's render thread.
/// </summary>
/// <remarks>
/// Graphics resources belong to the thread that owns the rendering context, and on WebAssembly that
/// is a hard boundary rather than a convention: Avalonia renders on a dedicated web worker holding
/// the only WebGL context, so a texture uploaded from anywhere else does not exist as far as the
/// renderer is concerned. Avalonia exposes no scheduler for that thread -- <c>PostServerJob</c> and
/// <c>InvokeServerJobAsync</c> are internal -- but a custom composition visual is called back on it,
/// which is enough to capture the thread's synchronization context.
/// </remarks>
public static class RenderThreadScheduler
{
    // A visual can only reach the compositor it is currently attached to, and a backend can have
    // one per top level, so every attached visual carries its own probe.
    private static readonly Dictionary<Visual, CompositionCustomVisual> hosts = [];
    private static SynchronizationContext? captured;
    private static volatile bool reached;

    /// <summary>
    /// The render thread's context, or null until that thread has been reached or when it has no
    /// context to post to.
    /// </summary>
    public static SynchronizationContext? Context => Volatile.Read(ref captured);

    internal static void DisposeOnRenderThread(Action dispose)
    {
        if (Context is { } scheduler && Environment.CurrentManagedThreadId != ThreadId)
            scheduler.Post(static state => ((Action)state!).Invoke(), dispose);
        else
            dispose();
    }

    /// <summary>Managed id of the render thread, for telling it apart from the caller's.</summary>
    public static int ThreadId { get; private set; }

    /// <summary>
    /// Starts the heartbeat that reaches the render thread. Nothing happens until
    /// <paramref name="visual"/> belongs to a compositor.
    /// </summary>
    public static void Attach(Visual visual)
    {
        ArgumentNullException.ThrowIfNull(visual);

        if (ElementComposition.GetElementVisual(visual) is not { } element)
            return;

        if (hosts.TryGetValue(visual, out CompositionCustomVisual? existing))
        {
            // A probe belongs to the compositor that made it, so moving between top levels on a
            // backend with one compositor each leaves the old one behind.
            if (ReferenceEquals(existing.Compositor, element.Compositor))
                return;

            hosts.Remove(visual);
        }

        CompositionCustomVisual created = element.Compositor.CreateCustomVisual(new RenderThreadProbe());
        ElementComposition.SetElementChildVisual(visual, created);
        hosts[visual] = created;
        created.SendHandlerMessage(RenderThreadProbe.Start);
    }

    public static void Detach(Visual visual)
    {
        ArgumentNullException.ThrowIfNull(visual);

        if (!hosts.Remove(visual, out CompositionCustomVisual? probe))
            return;

        if (ReferenceEquals(ElementComposition.GetElementChildVisual(visual), probe))
            ElementComposition.SetElementChildVisual(visual, null);
    }

    internal static void Capture()
    {
        if (reached)
            return;

        if (SynchronizationContext.Current is not { } context)
            return;

        ThreadId = Environment.CurrentManagedThreadId;
        Volatile.Write(ref captured, context);
        reached = true;
    }
}

/// <summary>Draws nothing; it exists only to be called back on the render thread.</summary>
internal sealed class RenderThreadProbe : CompositionCustomVisualHandler
{
    public static readonly object Start = new();

    public override void OnMessage(object message)
    {
        if (ReferenceEquals(message, Start))
            RegisterForNextAnimationFrameUpdate();
    }

    public override void OnAnimationFrameUpdate() => RenderThreadScheduler.Capture();

    public override void OnRender(ImmediateDrawingContext drawingContext)
    {
    }
}
