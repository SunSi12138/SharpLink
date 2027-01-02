namespace SharpLink.Client;

// A native reader may close autonomously while its consumer is paused, or
// deliver cancellation before a replacement iterator finishes disposing.
// Install before the first MoveNext. The reader owns the callback thereafter.
internal interface IPhysicalOutput
{
    void OnReleased(Action release);
}
