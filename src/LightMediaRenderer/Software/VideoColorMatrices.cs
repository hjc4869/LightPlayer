#nullable enable
using LightMediaRenderer.Contracts;

namespace LightMediaRenderer.Software;

// Shared matrix preparation for Shaders/VideoColorPlan.cs and VideoCpuColorPipeline.cs.
internal static class VideoColorMatrices
{
    private static readonly float[] DolbyVisionLmsToRgb =
    [
        3.06441879f, -2.16597676f, 0.10155818f,
        -0.65612108f, 1.78554118f, -0.12943749f,
        0.01736321f, -0.04725154f, 1.03004253f,
    ];

    /// <summary>The red and blue luma weights that define a Y'CbCr matrix.</summary>
    public static (double Red, double Blue) YCbCrWeights(VideoColorSpace space) => space switch
    {
        VideoColorSpace.Bt601 => (0.299, 0.114),
        VideoColorSpace.Bt2020 => (0.2627, 0.0593),
        _ => (0.2126, 0.0722),
    };

    /// <summary>The RPU's YCC-to-RGB matrix in rows of four, with its nonlinear offset folded into the fourth column.</summary>
    public static float[] DolbyVisionNonlinear(DolbyVisionMetadata metadata)
    {
        float[] matrix = metadata.NonlinearMatrix, offset = metadata.NonlinearOffset;
        var affine = new float[12];
        for (int row = 0; row < 3; row++)
        {
            int source = row * 3;
            int destination = row * 4;
            affine[destination] = matrix[source];
            affine[destination + 1] = matrix[source + 1];
            affine[destination + 2] = matrix[source + 2];
            affine[destination + 3] = -(
                matrix[source] * offset[0] +
                matrix[source + 1] * offset[1] +
                matrix[source + 2] * offset[2]);
        }

        return affine;
    }

    /// <summary>The RPU's RGB-to-LMS matrix followed by the fixed BT.2020 LMS-to-RGB transform.</summary>
    public static float[] DolbyVisionLinear(DolbyVisionMetadata metadata)
    {
        float[] matrix = metadata.LinearMatrix;
        var combined = new float[9];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                combined[(row * 3) + column] =
                    DolbyVisionLmsToRgb[row * 3] * matrix[column] +
                    DolbyVisionLmsToRgb[(row * 3) + 1] * matrix[3 + column] +
                    DolbyVisionLmsToRgb[(row * 3) + 2] * matrix[6 + column];
            }
        }

        return combined;
    }
}
