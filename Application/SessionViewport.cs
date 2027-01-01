namespace SerialBench.Application;

public enum SessionViewportState { Empty, TailAligned, TailVisible, Historical }

/// <summary>Geometry of the actual projection tail, not the staged buffer or padded extent.
/// Coordinates use the same vertical layout coordinate system.</summary>
public readonly record struct SessionViewport(double Top, double Height, double? TailEnd)
{
    public const double LayoutTolerance = 0.5;
    public double Bottom => Top + Height;

    // A missing tail coordinate in a nonempty projection is represented by positive infinity.
    public SessionViewportState State => TailEnd is not double tail ? SessionViewportState.Empty :
        tail > Bottom + LayoutTolerance || tail < Top - LayoutTolerance ? SessionViewportState.Historical :
        tail >= Bottom - LayoutTolerance ? SessionViewportState.TailAligned : SessionViewportState.TailVisible;

    /// <summary>Desired viewport top after arrival, in unchanged existing content coordinates.
    /// Historical views retain their anchor; a visible tail consumes spare space first.</summary>
    public double TopAfterArrival(double newTailEnd) => State switch
    {
        SessionViewportState.Empty or SessionViewportState.TailAligned or SessionViewportState.TailVisible =>
            Math.Max(Top, newTailEnd - Height),
        _ => Top
    };

    /// <summary>Maximum top for intentional trailing space; never scroll beyond the tail end.</summary>
    public static double MaximumTop(double? tailEnd) => Math.Max(0, tailEnd ?? 0);
}
