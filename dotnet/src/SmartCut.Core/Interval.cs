namespace SmartCut.Core;

/// <summary>A stretch of time in seconds, written [start, end] in SmartCut's JSON files.</summary>
public readonly record struct Interval(double Start, double End)
{
    public double Duration => End - Start;
}
