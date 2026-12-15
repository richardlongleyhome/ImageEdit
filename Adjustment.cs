using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>Colour adjustments for drawing: a colour matrix followed by a midtone (gamma) curve.</summary>
public sealed class Adjustment(ColorMatrix matrix, float gamma)
{
    public ColorMatrix Matrix { get; } = matrix;

    /// <summary>out = in ^ Gamma, after the matrix. Below 1 brightens the midtones; above 1 darkens them.</summary>
    public float Gamma { get; } = gamma;

    public void ApplyTo(ImageAttributes attributes)
    {
        attributes.SetColorMatrix(Matrix);
        if (Math.Abs(Gamma - 1) > 0.001f) attributes.SetGamma(Gamma);
    }
}

/// <summary>
/// Correction made by <see cref="AutoCorrect"/>: the tones between <see cref="Black"/> and
/// <see cref="White"/> (0..1) are stretched to the full range, then the midtones get the <see cref="Gamma"/> curve.
/// The brightness and colour settings from before are kept so that the correction can be removed again,
/// and <see cref="Description"/> says what was changed.
/// </summary>
public sealed record Levels(float Black, float White, float Gamma, int BrightnessBefore, int ColourBefore, string Description);
