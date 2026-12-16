namespace SlidePilot.Engine;

/// <summary>Result of an automatic orientation detector (clockwise delta in degrees: 0, 90, 180, or 270).</summary>
public sealed record OrientationPrediction(int DeltaDegrees, float Confidence);

/// <summary>
/// Pluggable slide orientation detector (e.g. local ONNX classifier or external vision backend).
/// Operates on an already-saved preview/thumbnail JPEG path.
/// </summary>
public interface IOrientationDetector
{
    Task<OrientationPrediction> DetectAsync(string imagePath, CancellationToken ct = default);
}

public sealed record SlideRotationItem(int Position, int Delta);

public sealed record BatchRotateResult(int RotatedCount, IReadOnlyList<int> Positions);
