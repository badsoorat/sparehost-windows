using System.Threading.Channels;
using Sparehost.Engine;

namespace Sparehost;

/// <summary>
/// Hands keys and the pointer to a machine's screen on a thread of its own, in order, so a machine that is slow to take
/// them never holds up the window. Pointer moves that pile up are dropped but the last: only the newest place matters.
/// </summary>
sealed class InputPump : IDisposable
{
    readonly record struct Input(char Kind, int A, int B, PointerButtons Buttons);
    readonly Channel<Input> line = Channel.CreateUnbounded<Input>(new() { SingleReader = true });

    public InputPump(IScreen screen) => _ = Task.Run(async () =>
    {
        await foreach (var first in line.Reader.ReadAllAsync())
        {
            var input = first;
            while (input.Kind == 'p' && line.Reader.TryPeek(out var next) && next.Kind == 'p' && next.Buttons == input.Buttons && line.Reader.TryRead(out next)) input = next;
            try
            {
                switch (input.Kind)
                {
                    case 'p': screen.Pointer(input.A, input.B, input.Buttons); break;
                    case 's': screen.Scroll(input.A, input.B); break;
                    default: screen.Key(input.A, input.B == 1); break;
                }
            }
            // The machine may stop between a key press and this line: there is nothing left to type into.
            catch (Exception e) when (e is Failure or IOException or ObjectDisposedException or InvalidOperationException) { }
            // Anything else is a fault: this key is lost, the next ones still go.
            catch (Exception e) { App.LogOnce("input", e); }
        }
    });

    public void Pointer(int x, int y, PointerButtons buttons) => line.Writer.TryWrite(new('p', x, y, buttons));
    public void Scroll(int dx, int dy) => line.Writer.TryWrite(new('s', dx, dy, 0));
    public void Key(int code, bool down) => line.Writer.TryWrite(new('k', code, down ? 1 : 0, 0));
    public void Dispose() => line.Writer.TryComplete();
}
