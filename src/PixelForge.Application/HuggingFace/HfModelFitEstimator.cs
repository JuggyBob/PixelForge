using PixelForge.Domain.Models;

namespace PixelForge.Application.HuggingFace;

/// <summary>
/// Estimates whether a model file fits the local GPU/RAM budget. The file
/// size is the fp16 safetensors weight size (or the quantized GGUF size);
/// estimated VRAM adds activation/overhead headroom: 1.45x the weights for
/// safetensors (fp16 weights plus activations at typical generation sizes)
/// and 1.2x for GGUF (quantized weights plus a smaller runtime footprint).
/// Rules, in order: estimated VRAM within 90% of dedicated VRAM fits the GPU;
/// a GGUF whose weights fit in 75% of RAM and whose estimate is within 2.2x
/// VRAM can partially offload; weights * 1.4 within 80% of RAM fits RAM-only
/// (CPU generation); anything else is too large. Unknown VRAM (0) skips the
/// GPU checks and falls through to the RAM-only rule.
/// </summary>
public static class HfModelFitEstimator
{
    public static HfFitResult Evaluate(long fileBytes, bool isGguf, long vramBytes, long ramBytes)
    {
        if (fileBytes <= 0)
        {
            return new HfFitResult
            {
                Level = HfFitLevel.TooLarge,
                EstimatedVramBytes = 0,
                MessageKey = "Model size is unknown, so hardware fit cannot be estimated."
            };
        }

        var estimatedVram = (long)(fileBytes * (isGguf ? 1.2 : 1.45));

        if (vramBytes > 0 && estimatedVram <= vramBytes * 0.9)
        {
            return new HfFitResult
            {
                Level = HfFitLevel.FitsGpu,
                EstimatedVramBytes = estimatedVram,
                MessageKey = "Fits your GPU memory."
            };
        }

        if (isGguf && vramBytes > 0 &&
            fileBytes <= ramBytes * 0.75 &&
            estimatedVram <= vramBytes * 2.2)
        {
            return new HfFitResult
            {
                Level = HfFitLevel.PartialOffload,
                EstimatedVramBytes = estimatedVram,
                MessageKey = "Partial GPU offload: part of the model stays in system RAM."
            };
        }

        if (fileBytes * 1.4 <= ramBytes * 0.8)
        {
            return new HfFitResult
            {
                Level = HfFitLevel.FitsRamOnly,
                EstimatedVramBytes = estimatedVram,
                MessageKey = "Fits in system RAM only; generation will be slow."
            };
        }

        return new HfFitResult
        {
            Level = HfFitLevel.TooLarge,
            EstimatedVramBytes = estimatedVram,
            MessageKey = "Too large for the available GPU and system memory."
        };
    }
}