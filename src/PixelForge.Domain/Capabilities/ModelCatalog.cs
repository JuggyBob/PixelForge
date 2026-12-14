using PixelForge.Domain.Models;

namespace PixelForge.Domain.Capabilities;

public static class ModelCatalog
{
    private const string RealEsrganLicenseUrl = "https://github.com/xinntao/Real-ESRGAN/blob/master/LICENSE";

    public static readonly ModelDescriptor RealEsrganX4Plus = new()
    {
        Id = "realesrgan-x4plus",
        Name = "Real-ESRGAN x4plus",
        Version = "1.0 (2021)",
        Architecture = "RRDBNet, 23 blocks (x4)",
        IntendedUse = "General photographs and detailed real-world imagery",
        ScaleFactor = 4,
        FileName = "real_esrgan_x4plus.onnx",
        FileSizeBytes = 67_051_616,
        Sha256 = "5C586662929CBC686C1A5C38D9C060DBDB4EA5863A1F7672B8C0761E6B89C033",
        DownloadUrl = "https://huggingface.co/SceneWorks/real-esrgan-onnx/resolve/main/real_esrgan_x4.onnx",
        SourceUrl = "https://github.com/xinntao/Real-ESRGAN",
        LicenseName = "BSD-3-Clause",
        LicenseUrl = RealEsrganLicenseUrl,
        SourceDescription = "ONNX export of the official RealESRGAN_x4plus.pth weights, published by SceneWorks with a documented SHA-256.",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        DefaultTileSize = 256,
        DefaultOverlap = 32,
        Tags = ["Photo", "4×", "General"],
        Notes = "Detailed restoration. Uses more GPU memory than the compact general model; tiling keeps large images safe.",
        SortOrder = 10,
        IsRecommended = true
    };

    public static readonly ModelDescriptor UltraSharp4x = new()
    {
        Id = "4x-ultrasharp",
        Name = "4x UltraSharp",
        Version = "ONNX export (fp32, opset 17)",
        Architecture = "ESRGAN RRDB (23 blocks)",
        IntendedUse = "Maximum-detail photographic upscaling",
        ScaleFactor = 4,
        FileName = "4x-UltraSharp-fp32-opset17.onnx",
        FileSizeBytes = 67_002_795,
        Sha256 = "C83E0BF4FE1051EC7F2330614AA2EDEF0AD589D59C718934897A93459B180DD1",
        DownloadUrl = "https://huggingface.co/Kim2091/UltraSharp/resolve/main/ONNX/4x-UltraSharp-fp32-opset17.onnx",
        SourceUrl = "https://huggingface.co/Kim2091/UltraSharp",
        LicenseName = "CC-BY-NC-SA-4.0",
        LicenseUrl = "https://creativecommons.org/licenses/by-nc-sa/4.0/",
        SourceDescription = "fp32 ONNX export (opset 17) published by Kim2091 in the UltraSharp repository.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = true,
        DefaultTileSize = 256,
        DefaultOverlap = 32,
        Tags = ["Photo", "4×", "Detail"],
        Notes = "Maximum-detail ESRGAN RRDB variant; tile defaults mirror Real-ESRGAN x4plus (256, overlap 32). CPU inference verified; DirectML unverified. Licence CC-BY-NC-SA-4.0 is non-commercial: this model must not be used for commercial purposes.",
        SortOrder = 15
    };

    public static readonly ModelDescriptor RealEsrganX2Plus = new()
    {
        Id = "realesrgan-x2plus",
        Name = "Real-ESRGAN x2plus",
        Version = "1.0 (2021)",
        Architecture = "RRDBNet, 23 blocks (x2)",
        IntendedUse = "Photographs where a gentler 2× enlargement is preferred",
        ScaleFactor = 2,
        FileName = "real_esrgan_x2plus.onnx",
        FileSizeBytes = 67_073_434,
        Sha256 = "7115BA92E8A1BFA63D68558EF006EF3D91273A068D321B1439F8BB1C9179002C",
        DownloadUrl = "https://huggingface.co/SceneWorks/real-esrgan-onnx/resolve/main/real_esrgan_x2.onnx",
        SourceUrl = "https://github.com/xinntao/Real-ESRGAN",
        LicenseName = "BSD-3-Clause",
        LicenseUrl = RealEsrganLicenseUrl,
        SourceDescription = "ONNX export of the official RealESRGAN_x2plus.pth weights, published by SceneWorks with a documented SHA-256.",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 2× height and width",
        SupportsDynamicInput = true,
        DefaultTileSize = 320,
        DefaultOverlap = 32,
        Tags = ["Photo", "2×", "General"],
        Notes = "Preserves more of the original look at a lower enlargement factor.",
        SortOrder = 20
    };

    public static readonly ModelDescriptor RealEsrganX4PlusAnime = new()
    {
        Id = "realesrgan-x4plus-anime",
        Name = "Real-ESRGAN x4plus Anime 6B",
        Version = "0.2.2.4 (2021)",
        Architecture = "RRDBNet, 6 blocks (x4)",
        IntendedUse = "Anime, line art, illustrations and other flat-colour artwork",
        ScaleFactor = 4,
        FileName = "realesrgan_x4plus_anime_6b.onnx",
        FileSizeBytes = 18_352_469,
        Sha256 = "45BD54934AEABE8DF744C8FDACB9E8846C9B55CB4E60C499DB77405D1625A667",
        DownloadUrl = "https://huggingface.co/RekluzLabs/realesrgan_anime6b.onnx/resolve/main/realesrgan_anime6b.onnx",
        SourceUrl = "https://github.com/xinntao/Real-ESRGAN",
        LicenseName = "BSD-3-Clause",
        LicenseUrl = RealEsrganLicenseUrl,
        SourceDescription = "ONNX conversion of the official RealESRGAN_x4plus_anime_6B weights. PixelForge verified all 192 weight tensors against the official checkpoint (exact hash match).",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        IsAnime = true,
        DefaultTileSize = 256,
        DefaultOverlap = 32,
        Tags = ["Anime", "4×", "Illustration"],
        Notes = "Do not use for natural photographs; the 6-block anime model intentionally produces sharper, stylised edges.",
        SortOrder = 30
    };

    public static readonly ModelDescriptor RealEsrganGeneralX4V3 = new()
    {
        Id = "realesrgan-general-x4v3",
        Name = "Real-ESRGAN General x4 v3",
        Version = "0.2.5 (2022)",
        Architecture = "SRVGGNetCompact (x4)",
        IntendedUse = "Fast general-purpose upscaling for photos, screenshots and mixed content",
        ScaleFactor = 4,
        FileName = "realesr-general-x4v3.onnx",
        FileSizeBytes = 4_871_181,
        Sha256 = "09B757ACCD747D7E423C1D352B3E8F23E77CC5742D04BAE958D4EB8082B76FA4",
        DownloadUrl = "https://huggingface.co/Heliosoph/realesrgan-onnx/resolve/main/realesr-general-x4v3.onnx",
        SourceUrl = "https://github.com/xinntao/Real-ESRGAN",
        LicenseName = "BSD-3-Clause",
        LicenseUrl = RealEsrganLicenseUrl,
        SourceDescription = "ONNX export of the official realesr-general-x4v3 weights, re-hosted by Heliosoph under the upstream BSD-3-Clause licence.",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        DefaultTileSize = 512,
        DefaultOverlap = 32,
        Tags = ["General", "4×", "Fast"],
        Notes = "A compact model that is a good default when speed matters more than maximum detail.",
        SortOrder = 40
    };

    public static readonly ModelDescriptor RealEsrganGeneralWdnX4V3 = new()
    {
        Id = "realesrgan-general-wdn-x4v3",
        Name = "Real-ESRGAN General WDN x4v3",
        Version = "x4v3 WDN variant · ONNX export",
        Architecture = "SRVGGNetCompact (x4, denoising)",
        IntendedUse = "Noisy or compressed general photographs, screenshots and mixed content",
        ScaleFactor = 4,
        FileName = "realesr-general-wdn-x4v3.onnx",
        FileSizeBytes = 4_866_418,
        Sha256 = "1A94B28646B806071CF2D8D2D28D71E7F4B0CFC375536AA00C6C70856F115ECE",
        DownloadUrl = "https://huggingface.co/vikasghodke/real-esrgan-onnx/resolve/main/onnx/realesr-general-wdn-x4v3.onnx",
        SourceUrl = "https://github.com/xinntao/Real-ESRGAN",
        LicenseName = "BSD-3-Clause",
        LicenseUrl = RealEsrganLicenseUrl,
        SourceDescription = "ONNX export published by vikasghodke in real-esrgan-onnx (onnx/realesr-general-wdn-x4v3.onnx); the wavelet-denoising (WDN) variant of the general x4v3 model. Distinct weights from realesr-general-x4v3: different file name, size and SHA-256.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = true,
        DefaultTileSize = 512,
        DefaultOverlap = 32,
        Tags = ["General", "4×", "Denoise"],
        Notes = "Wavelet-denoising variant of the compact general x4v3 model, intended for noisy or compressed inputs rather than clean sources. Tile defaults mirror Real-ESRGAN General x4 v3 (512, overlap 32). CPU inference verified; DirectML unverified.",
        SortOrder = 41
    };

    public static readonly ModelDescriptor RealEsrganAnimeVideoV3 = new()
    {
        Id = "realesr-animevideov3",
        Name = "Real-ESRGAN AnimeVideo v3",
        Version = "0.2.5 (2022)",
        Architecture = "SRVGGNetCompact (x4)",
        IntendedUse = "Anime and animation, including frame-by-frame video upscaling",
        ScaleFactor = 4,
        FileName = "realesr-animevideov3.onnx",
        FileSizeBytes = 2_492_908,
        Sha256 = "78BAA685A1A92CAC6E14AB2AF2A8AD0EF56FA48629563B1414E3A7ACC54D86E2",
        DownloadUrl = "https://huggingface.co/skillsafe-ai/realesr-animevideov3/resolve/main/model.onnx",
        SourceUrl = "https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0",
        LicenseName = "BSD-3-Clause",
        LicenseUrl = RealEsrganLicenseUrl,
        SourceDescription = "Dynamic-shape ONNX conversion of the official realesr-animevideov3.pth weights. Upstream checkpoint SHA-256 b8a8376811077954d82ca3fcf476f1ac3da3e8a68a4f4d71363008000a18b75d.",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        IsAnime = true,
        DefaultTileSize = 256,
        DefaultOverlap = 32,
        Tags = ["Anime", "4×", "Video frames"],
        Notes = "Specialized for animation. In the Video Upscaler it runs frame by frame, so very fast motion can still show temporal shimmer.",
        SortOrder = 50
    };

    public static readonly ModelDescriptor Waifu2xCunet = new()
    {
        Id = "waifu2x-cunet",
        Name = "Waifu2x CUnet",
        Version = "2022-07-28",
        Architecture = "CUnet (NCNN/Vulkan)",
        IntendedUse = "Anime, line art and clean illustrations with configurable denoising",
        ScaleFactor = 2,
        FileName = "waifu2x-ncnn-20220728-windows.zip",
        FileSizeBytes = 35_528_876,
        Sha256 = "3F60BA0B26763C602CB75178C2051BF0C46F3CC9D13975A052A902773988A34B",
        DownloadUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan/releases/download/20220728/waifu2x-ncnn-vulkan-20220728-windows.zip",
        SourceUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan/blob/master/LICENSE",
        SourceDescription = "Official waifu2x-ncnn-vulkan Windows release; the package contains the executable and CUnet/upconv model directories.",
        InputDescription = "PNG/JPEG/WebP RGB or RGBA image; alpha is preserved by the PNG output path",
        OutputDescription = "2× or 4× PNG, then re-encoded to the selected PixelForge output format",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        Backend = ModelBackendKind.NcnnVulkan,
        RuntimeId = "waifu2x-ncnn-20220728",
        ModelDirectoryName = "waifu2x-ncnn-vulkan-20220728-windows/models-cunet",
        DefaultNoiseLevel = 0,
        SupportedNoiseLevels = [-1, 0, 1, 2, 3],
        SupportedScales = [2, 4],
        IsAnime = true,
        DefaultTileSize = 0,
        DefaultOverlap = 0,
        Tags = ["Anime", "2×", "Denoise", "NCNN"],
        Notes = "Noise level controls the model variant: -1 is minimal processing, 0-3 increase denoising. The NCNN path uses Vulkan for GPU execution and can fall back to CPU.",
        SortOrder = 60
    };

    public static readonly ModelDescriptor Waifu2xUpconvAnime = new()
    {
        Id = "waifu2x-upconv-anime",
        Name = "Waifu2x Upconv Anime",
        Version = "2022-07-28",
        Architecture = "Upconv 7 anime model (NCNN/Vulkan)",
        IntendedUse = "Anime and illustration line art where the smaller upconv model is preferred",
        ScaleFactor = 2,
        FileName = "waifu2x-ncnn-20220728-windows.zip",
        FileSizeBytes = 35_528_876,
        Sha256 = "3F60BA0B26763C602CB75178C2051BF0C46F3CC9D13975A052A902773988A34B",
        DownloadUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan/releases/download/20220728/waifu2x-ncnn-vulkan-20220728-windows.zip",
        SourceUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan/blob/master/LICENSE",
        SourceDescription = "Official waifu2x-ncnn-vulkan Windows release; models-upconv_7_anime_style_art_rgb.",
        InputDescription = "PNG/JPEG/WebP RGB or RGBA image; alpha is preserved by the PNG output path",
        OutputDescription = "2× or 4× PNG, then re-encoded to the selected PixelForge output format",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        Backend = ModelBackendKind.NcnnVulkan,
        RuntimeId = "waifu2x-ncnn-20220728",
        ModelDirectoryName = "waifu2x-ncnn-vulkan-20220728-windows/models-upconv_7_anime_style_art_rgb",
        DefaultNoiseLevel = 0,
        SupportedNoiseLevels = [-1, 0, 1, 2, 3],
        SupportedScales = [2, 4],
        IsAnime = true,
        DefaultTileSize = 0,
        DefaultOverlap = 0,
        Tags = ["Anime", "Line art", "2×", "NCNN"],
        Notes = "A smaller, faster upconv model. Choose CUnet for stronger restoration or this model for lighter line-art upscaling.",
        SortOrder = 61
    };

    public static readonly ModelDescriptor Waifu2xUpconvPhoto = new()
    {
        Id = "waifu2x-upconv-photo",
        Name = "Waifu2x Upconv Photo",
        Version = "2022-07-28",
        Architecture = "Upconv 7 photo model (NCNN/Vulkan)",
        IntendedUse = "Photographs and mixed content with the smaller upconv model",
        ScaleFactor = 2,
        FileName = "waifu2x-ncnn-20220728-windows.zip",
        FileSizeBytes = 35_528_876,
        Sha256 = "3F60BA0B26763C602CB75178C2051BF0C46F3CC9D13975A052A902773988A34B",
        DownloadUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan/releases/download/20220728/waifu2x-ncnn-vulkan-20220728-windows.zip",
        SourceUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/nihui/waifu2x-ncnn-vulkan/blob/master/LICENSE",
        SourceDescription = "Official waifu2x-ncnn-vulkan Windows release; models-upconv_7_photo.",
        InputDescription = "PNG/JPEG/WebP RGB or RGBA image; alpha is preserved by the PNG output path",
        OutputDescription = "2× or 4× PNG, then re-encoded to the selected PixelForge output format",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        Backend = ModelBackendKind.NcnnVulkan,
        RuntimeId = "waifu2x-ncnn-20220728",
        ModelDirectoryName = "waifu2x-ncnn-vulkan-20220728-windows/models-upconv_7_photo",
        DefaultNoiseLevel = 0,
        SupportedNoiseLevels = [-1, 0, 1, 2, 3],
        SupportedScales = [2, 4],
        DefaultTileSize = 0,
        DefaultOverlap = 0,
        Tags = ["Photo", "2×", "NCNN"],
        Notes = "The photo-oriented upconv model. For maximum photographic detail, compare with Real-ESRGAN x4plus.",
        SortOrder = 62
    };

    public static readonly ModelDescriptor RealCuganSe = new()
    {
        Id = "realcugan-se",
        Name = "Real-CUGAN SE",
        Version = "2022-07-28",
        Architecture = "Cascade U-Net SE (NCNN/Vulkan)",
        IntendedUse = "Anime and illustration reconstruction with 2×, 3× or 4× output and denoise control",
        ScaleFactor = 2,
        FileName = "realcugan-ncnn-20220728-windows.zip",
        FileSizeBytes = 45_977_449,
        Sha256 = "C6E08D46C11704B1E3A1ADA9DDD591CB5005F52F132136C8633BA25DEF400E01",
        DownloadUrl = "https://github.com/nihui/realcugan-ncnn-vulkan/releases/download/20220728/realcugan-ncnn-vulkan-20220728-windows.zip",
        SourceUrl = "https://github.com/nihui/realcugan-ncnn-vulkan",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/bilibili/ailab/blob/main/Real-CUGAN/LICENSE",
        SourceDescription = "Official Real-CUGAN NCNN/Vulkan Windows release; models-se standard model directory. Upstream Real-CUGAN weights are MIT.",
        InputDescription = "PNG/JPEG/WebP RGB or RGBA image; alpha is preserved by the PNG output path",
        OutputDescription = "2×, 3× or 4× PNG, then re-encoded to the selected PixelForge output format",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        Backend = ModelBackendKind.NcnnVulkan,
        RuntimeId = "realcugan-ncnn-20220728",
        ModelDirectoryName = "realcugan-ncnn-vulkan-20220728-windows/models-se",
        DefaultNoiseLevel = -1,
        SupportedNoiseLevels = [-1, 0, 1, 2, 3],
        SupportedScales = [2, 3, 4],
        IsAnime = true,
        DefaultTileSize = 0,
        DefaultOverlap = 0,
        Tags = ["Anime", "2×/3×/4×", "Denoise", "NCNN"],
        Notes = "Standard restored model. Noise levels: -1 no denoise, 0 conservative, 1-3 increasing denoise strength.",
        SortOrder = 70
    };

    public static readonly ModelDescriptor RealCuganPro = new()
    {
        Id = "realcugan-pro",
        Name = "Real-CUGAN Pro",
        Version = "2022-07-28",
        Architecture = "Cascade U-Net Pro (NCNN/Vulkan)",
        IntendedUse = "Anime and illustration reconstruction with the Pro model",
        ScaleFactor = 2,
        FileName = "realcugan-ncnn-20220728-windows.zip",
        FileSizeBytes = 45_977_449,
        Sha256 = "C6E08D46C11704B1E3A1ADA9DDD591CB5005F52F132136C8633BA25DEF400E01",
        DownloadUrl = "https://github.com/nihui/realcugan-ncnn-vulkan/releases/download/20220728/realcugan-ncnn-vulkan-20220728-windows.zip",
        SourceUrl = "https://github.com/nihui/realcugan-ncnn-vulkan",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/bilibili/ailab/blob/main/Real-CUGAN/LICENSE",
        SourceDescription = "Official Real-CUGAN NCNN/Vulkan Windows release; models-pro directory. Upstream Real-CUGAN weights are MIT.",
        InputDescription = "PNG/JPEG/WebP RGB or RGBA image; alpha is preserved by the PNG output path",
        OutputDescription = "2×, 3× or 4× PNG, then re-encoded to the selected PixelForge output format",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        Backend = ModelBackendKind.NcnnVulkan,
        RuntimeId = "realcugan-ncnn-20220728",
        ModelDirectoryName = "realcugan-ncnn-vulkan-20220728-windows/models-pro",
        DefaultNoiseLevel = -1,
        SupportedNoiseLevels = [-1, 0, 3],
        SupportedScales = [2, 3, 4],
        IsAnime = true,
        DefaultTileSize = 0,
        DefaultOverlap = 0,
        Tags = ["Anime", "Pro", "2×/3×/4×", "NCNN"],
        Notes = "Pro model directory supports no-denoise, conservative and denoise-3x variants. Intermediate noise levels are not available in this release.",
        SortOrder = 71
    };

    public static readonly ModelDescriptor SwinIrRealSrX4 = new()
    {
        Id = "swinir-real-sr-x4",
        Name = "SwinIR Real-SR x4",
        Version = "v0.0 checkpoint · 2026 ONNX export",
        Architecture = "SwinIR-M real-world SR, fixed 64×64 tiles",
        IntendedUse = "Alternative transformer-based 4× restoration for photographs and detailed images",
        ScaleFactor = 4,
        FileName = "swinir_realsr_x4.onnx",
        FileSizeBytes = 121_756_205,
        Sha256 = "5505E2D8BACEAC077A0978CDAD5174F4D1EBA28DCD417607AED6A4FCD271FAE3",
        DownloadUrl = "https://huggingface.co/Heliosoph/swinir-onnx/resolve/main/swinir_realsr_x4.onnx",
        SourceUrl = "https://github.com/JingyunLiang/SwinIR",
        LicenseName = "Apache-2.0",
        LicenseUrl = "https://github.com/JingyunLiang/SwinIR/blob/main/LICENSE",
        SourceDescription = "ONNX re-export by Heliosoph of the official SwinIR real-world x4 checkpoint. The exported graph has a fixed 64×64 input; PixelForge uses a padded fixed-tile pipeline.",
        InputDescription = "RGB float32, NCHW, fixed 64×64 input",
        OutputDescription = "RGB float32, 4× output (256×256 for a full tile)",
        SupportsDynamicInput = false,
        FixedInputWidth = 64,
        FixedInputHeight = 64,
        FixedTileOverlap = 8,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        DefaultTileSize = 64,
        DefaultOverlap = 8,
        Tags = ["Photo", "4×", "Restoration", "Transformer"],
        Notes = "SwinIR is a restoration model with a fixed input shape. PixelForge pads and crops each 64×64 tile; it is slower than Real-ESRGAN and is intended as an alternative reconstruction path, not a drop-in replacement.",
        SortOrder = 80
    };

    public static readonly ModelDescriptor Span4xNomosUni = new()
    {
        Id = "span-4x-nomos-uni",
        Name = "SPAN 4× (Nomos Uni)",
        Version = "2026 ONNX export",
        Architecture = "SPAN, fixed 256×256 tiles",
        IntendedUse = "Efficient 4× upscaling for photographs and illustrations; lighter than SwinIR",
        ScaleFactor = 4,
        FileName = "span_4x_256.onnx",
        FileSizeBytes = 1_725_161,
        Sha256 = "40D69000AF0139F1B0FEF058B187E11BADCC8BF2DCB904FE0112FEF289901778",
        DownloadUrl = "https://huggingface.co/Tomoali/4xNomosUni_span_multijpg-onnx/resolve/main/purephoto_nchw_256x256_fp32.onnx",
        SourceUrl = "https://github.com/hongyuanyu/SPAN",
        LicenseName = "CC-BY-4.0",
        LicenseUrl = "https://huggingface.co/Tomoali/4xNomosUni_span_multijpg-onnx/blob/main/LICENSE-CC-BY-4.0.txt",
        SourceDescription = "ONNX export by Tomoali of Phips/4xNomosUni_span_multijpg, based on the SPAN architecture. Fixed 256×256 input.",
        InputDescription = "RGB float32, NCHW, fixed 256×256 input",
        OutputDescription = "RGB float32, 4× output (1024×1024 for a full tile)",
        SupportsDynamicInput = false,
        FixedInputWidth = 256,
        FixedInputHeight = 256,
        FixedTileOverlap = 16,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        DefaultTileSize = 256,
        DefaultOverlap = 16,
        Tags = ["Photo", "Illustration", "4×", "Fast", "Fixed tile"],
        Notes = "Efficient SPAN restoration path. The ONNX export is by Tomoali, the base model by Phips, and the weights are CC-BY-4.0; attribution is retained in the model library. Fixed 256×256 tiles are padded and cropped by PixelForge.",
        SortOrder = 81
    };

    public static readonly ModelDescriptor SwinIrMx4Gan = new()
    {
        Id = "swinir-m-x4-gan",
        Name = "SwinIR-M x4 GAN (dynamic)",
        Version = "M x4 GAN checkpoint · ONNX export",
        Architecture = "SwinIR-M GAN (BSRGAN/DFO training)",
        IntendedUse = "Faithful restoration of real-world photos with compression artifacts and noise",
        ScaleFactor = 4,
        FileName = "swinir-m-x4-gan.onnx",
        FileSizeBytes = 61_316_800,
        Sha256 = "50A7B6FCAAD6C4F342C5E1D059916A3E5D48E89D1D311270A476A7CE6A2EA09F",
        DownloadUrl = "https://huggingface.co/rocca/swin-ir-onnx/resolve/main/003_realSR_BSRGAN_DFO_s64w8_SwinIR-M_x4_GAN.onnx",
        SourceUrl = "https://github.com/JingyunLiang/SwinIR",
        LicenseName = "Apache-2.0",
        LicenseUrl = "https://github.com/JingyunLiang/SwinIR/blob/main/LICENSE",
        SourceDescription = "ONNX export (003_realSR_BSRGAN_DFO_s64w8_SwinIR-M_x4_GAN) published in the rocca/swin-ir-onnx repository; upstream SwinIR project by JingyunLiang. Unlike the fixed-shape SwinIR Real-SR x4 entry, this export accepts dynamic input sizes.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        DefaultTileSize = 64,
        DefaultOverlap = 8,
        Tags = ["Photo", "4×", "Transformer", "Restoration"],
        Notes = "Dynamic-input SwinIR-M GAN trained with BSRGAN/DFO degradations for faithful restoration of compressed, noisy real-world photos. Tile defaults deliberately mirror the existing SwinIR entry (64, overlap 8) rather than a larger RRDB-style tile, keeping transformer tile memory conservative; the dynamic export still accepts other sizes. CPU inference verified; DirectML unverified.",
        SortOrder = 82
    };

    public static readonly ModelDescriptor Span4xKendata = new()
    {
        Id = "span-4x-kendata",
        Name = "SPAN 4x Kendata",
        Version = "ONNX export (fp32)",
        Architecture = "SPAN (48ch)",
        IntendedUse = "Clean, faithful 4× upscaling for photographs with minimal artifacts",
        ScaleFactor = 4,
        FileName = "4xSPANkendata_fp32.onnx",
        FileSizeBytes = 1_718_947,
        Sha256 = "7478C40953A5902EFD785EF1FE8E07A8BB7E7EE9B1977273550813CEEFAE6348",
        DownloadUrl = "https://raw.githubusercontent.com/terrainer/AI-Upscaling-Models/main/4xSPANkendata/4xSPANkendata_fp32.onnx",
        SourceUrl = "https://openmodeldb.info/models/4xSPANkendata",
        LicenseName = "CC-BY-SA-4.0",
        LicenseUrl = "https://creativecommons.org/licenses/by-sa/4.0/",
        SourceDescription = "fp32 ONNX export published in terrainer/AI-Upscaling-Models (4xSPANkendata/4xSPANkendata_fp32.onnx); model documented on OpenModelDB.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "RGB float32, NCHW, dynamic height and width, values 0–1",
        OutputDescription = "RGB float32, 4× height and width",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        DefaultTileSize = 256,
        DefaultOverlap = 16,
        Tags = ["Photo", "4×", "Faithful", "Fast"],
        Notes = "At 1,718,947 bytes (~1.7 MB) this is a tiny 4× photo model with almost no download or storage cost. Tile defaults mirror the existing SPAN entry (256, overlap 16). CPU inference verified; DirectML unverified.",
        SortOrder = 83
    };

    public static readonly ModelDescriptor ScunetGan = new()
    {
        Id = "scunet-gan",
        Name = "SCUNet GAN (Denoise)",
        Version = "2023 ONNX export",
        Architecture = "SCUNet Swin-Conv-UNet, blind color denoising",
        IntendedUse = "Noise and artifact reduction at the original resolution; separate from upscaling",
        ScaleFactor = 1,
        FileName = "SCUNet-GAN.onnx",
        FileSizeBytes = 91_264_256,
        Sha256 = "79AE6073C91C2D25D1F199137A67C8D0F0807DF27219CDD7D890F3CC6D5B43E7",
        DownloadUrl = "https://huggingface.co/deepghs/image_restoration/resolve/main/SCUNet-GAN.onnx",
        SourceUrl = "https://github.com/cszn/SCUNet",
        LicenseName = "Apache-2.0",
        LicenseUrl = "https://github.com/cszn/SCUNet/blob/main/LICENSE",
        SourceDescription = "ONNX export by deepghs of the official SCUNet GAN checkpoint. The upstream SCUNet weights and code are Apache-2.0.",
        ProviderSupport = "CPU validated · DirectML blocked (native ONNX Runtime crash)",
        VerificationStatus = "CPU inference verified; DirectML inference disabled after a native access-violation crash",
        InputDescription = "RGB float32, NCHW, 256×256 fixed tile (padded/cropped)",
        OutputDescription = "Restored RGB at the same resolution (1×)",
        SupportsDynamicInput = false,
        FixedInputWidth = 256,
        FixedInputHeight = 256,
        FixedTileOverlap = 32,
        MinimumInputSize = 256,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        CpuOnly = true,
        Task = ModelTask.ImageRestore,
        DefaultTileSize = 256,
        DefaultOverlap = 32,
        Tags = ["Denoise", "Restoration", "1×", "GAN", "CPU"],
        Notes = "A restoration model, not an upscaler. It runs at the source resolution; selecting 2×/4× in the Image Upscaler adds a conventional resize after restoration. CPU-only: DirectML inference produced a native ONNX Runtime crash in verification, so PixelForge intentionally uses the CPU path.",
        SortOrder = 90
    };

    public static readonly ModelDescriptor NafnetGoPro = new()
    {
        Id = "nafnet-gopro",
        Name = "NAFNet GoPro (Deblur)",
        Version = "2025 ONNX export",
        Architecture = "NAFNet width64, motion deblurring",
        IntendedUse = "Motion and focus deblurring at the original resolution; separate from sharpening and upscaling",
        ScaleFactor = 1,
        FileName = "NAFNet-GoPro-width64.onnx",
        FileSizeBytes = 275_371_113,
        Sha256 = "00C07294585512D162BC2313A2A12CD8D9CD532D0981D0D01F444BD48C4330CD",
        DownloadUrl = "https://huggingface.co/deepghs/image_restoration/resolve/main/NAFNet-GoPro-width64.onnx",
        SourceUrl = "https://github.com/megvii-research/NAFNet",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/megvii-research/NAFNet/blob/main/LICENSE",
        SourceDescription = "ONNX export by deepghs of the official NAFNet GoPro deblurring checkpoint. NAFNet code and weights are MIT.",
        InputDescription = "RGB float32, NCHW, dynamic height and width",
        OutputDescription = "Deblurred RGB at the same resolution (1×)",
        SupportsDynamicInput = true,
        SupportsStillImage = true,
        SupportsVideoFrames = false,
        Task = ModelTask.ImageRestore,
        DefaultTileSize = 256,
        DefaultOverlap = 16,
        Tags = ["Deblur", "Restoration", "1×", "NAFNet"],
        Notes = "A restoration model, not a sharpening filter. It runs at the source resolution; selecting 2×/4× adds a conventional resize after restoration.",
        SortOrder = 91
    };

    public static readonly ModelDescriptor Rife425Lite = new()
    {
        Id = "rife-4.25-lite",
        Name = "RIFE 4.25",
        Version = "4.25 (2024)",
        Architecture = "IFNet, lightweight frame interpolation",
        IntendedUse = "Generating intermediate video frames to raise the frame rate",
        ScaleFactor = 1,
        FileName = "rife_v425lite.onnx",
        FileSizeBytes = 22_677_513,
        Sha256 = "702802D0862AB78F2D72133C6BC3768E7E89B81756F7CD51D1055A2FE3D06577",
        DownloadUrl = "https://huggingface.co/t9749/rife-4.25-lite-onnx/resolve/main/rife_v425lite.onnx",
        SourceUrl = "https://github.com/hzwer/Practical-RIFE",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/hzwer/Practical-RIFE/blob/main/LICENSE",
        SourceDescription = "ONNX export of Practical-RIFE 4.25, distributed in the t9749/rife-4.25-lite-onnx repository. The upstream project publishes the code and model weights under the MIT licence; the ONNX conversion is also MIT.",
        InputDescription = "Two RGB float32 NCHW frames plus a timestep; height and width must be multiples of 64",
        OutputDescription = "One RGB float32 NCHW intermediate frame at the requested timestep",
        SupportsDynamicInput = true,
        SupportsStillImage = false,
        SupportsVideoFrames = true,
        Task = ModelTask.FrameInterpolation,
        InputSizeMultiple = 64,
        DefaultTileSize = 0,
        Tags = ["Video", "Interpolation", "RIFE"],
        Notes = "Used only for frame interpolation. It does not upscale resolution. Scene cuts are detected and are not interpolated across. Provenance audit: the asset's parameter count matches the full RIFE 4.25 network; the stable id retains the historical 'lite' suffix, but the UI no longer claims a reduced Lite network.",
        SortOrder = 100
    };

    public static readonly ModelDescriptor RifeV426X2 = new()
    {
        Id = "rife-v4.26-x2",
        Name = "RIFE v4.26 x2",
        Version = "4.26 (2024)",
        Architecture = "IFNet, lightweight frame interpolation (midpoint-only x2 export)",
        IntendedUse = "Newest RIFE midpoint interpolation; fastest option for 2x frame-rate conversion",
        ScaleFactor = 1,
        FileName = "rife_v426_x2.onnx",
        FileSizeBytes = 22_808_987,
        Sha256 = "51dde376c8bd71baab7ffab7e436188b5493f8e5e0308b6b05b0f3c700ae2737",
        DownloadUrl = "https://huggingface.co/Gaurox/frameshift-models/resolve/main/rife/rife_v426_x2.onnx",
        SourceUrl = "https://github.com/hzwer/Practical-RIFE",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/hzwer/Practical-RIFE/blob/main/LICENSE",
        SourceDescription = "ONNX export of Practical-RIFE 4.26 x2, distributed in the Gaurox/frameshift-models repository. The upstream Practical-RIFE project (hzwer) publishes the code and model weights under the MIT licence.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "Two RGB float32 NCHW frames (img0/img1), no timestep input; height and width must be multiples of 64",
        OutputDescription = "One RGB float32 NCHW midpoint frame",
        SupportsDynamicInput = true,
        SupportsStillImage = false,
        SupportsVideoFrames = true,
        Task = ModelTask.FrameInterpolation,
        InterpolationMidpointOnly = true,
        InputSizeMultiple = 64,
        DefaultTileSize = 0,
        Tags = ["Interpolation", "2x", "Fast"],
        Notes = "Midpoint-only (2x only): this export always outputs the frame halfway between its two inputs, so only 2x frame-rate conversion is valid. Height and width are padded to multiples of 64. Used only for frame interpolation; it does not upscale resolution. CPU inference verified; DirectML unverified.",
        SortOrder = 101
    };

    public static readonly ModelDescriptor IfrNetBVimeo = new()
    {
        Id = "ifrnet-b-vimeo",
        Name = "IFRNet-B (Vimeo90K)",
        Version = "Vimeo90K · ONNX export (opset 18)",
        Architecture = "IFRNet (Intermediate Feature Refine Network)",
        IntendedUse = "Alternate interpolation engine; strong general motion, slower than RIFE on CPU",
        ScaleFactor = 1,
        FileName = "ifrnet-vimeo.onnx",
        FileSizeBytes = 20_096_394,
        Sha256 = "2de41daa38d8432997fcb2e747d2fb5b4b8a5c01b9f6edd7066b225c4eab0955",
        DownloadUrl = "https://raw.githubusercontent.com/NoonLicht/MoonApp-IFRNet-ONNX/main/ifrnet-vimeo.onnx",
        SourceUrl = "https://github.com/ltkong218/IFRNet",
        LicenseName = "MIT",
        LicenseUrl = "https://github.com/ltkong218/IFRNet/blob/main/LICENSE",
        SourceDescription = "ONNX converted from the official MIT weights by NoonLicht/MoonApp-IFRNet-ONNX; the upstream IFRNet project (ltkong218/IFRNet) is MIT-licensed.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "Two RGB float32 NCHW frames plus a timestep; height and width must be multiples of 64",
        OutputDescription = "One RGB float32 NCHW intermediate frame at the requested timestep",
        SupportsDynamicInput = true,
        SupportsStillImage = false,
        SupportsVideoFrames = true,
        Task = ModelTask.FrameInterpolation,
        InputSizeMultiple = 64,
        DefaultTileSize = 0,
        Tags = ["Interpolation", "Quality", "General"],
        Notes = "Alternate interpolation engine with a timestep input, so 2x, 3x and 4x frame-rate conversion are all valid. Slower than RIFE on CPU. Used only for frame interpolation; it does not upscale resolution. CPU inference verified; DirectML unverified.",
        SortOrder = 102
    };

    public static readonly ModelDescriptor EmaVfiSmall = new()
    {
        Id = "ema-vfi-small",
        Name = "EMA-VFI Small",
        Version = "Small · dynamic ONNX export (opset 17)",
        Architecture = "EMA-VFI-Small (efficient attention)",
        IntendedUse = "Highest-quality interpolation for general motion; slower than RIFE",
        ScaleFactor = 1,
        FileName = "ema-vfi-small.onnx",
        FileSizeBytes = 58_503_505,
        Sha256 = "a2f58ae6bf9326b71012eb0f4a7bd19ce2c5e53e83f0dc98ff9342fdf32928c8",
        // Hosted on Hugging Face (JuggyBob/ema-vfi-small); SHA-256 pin above
        // is verified by the downloader on install.
        DownloadUrl = "https://huggingface.co/JuggyBob/ema-vfi-small/resolve/main/ema-vfi-small.onnx",
        SourceUrl = "https://github.com/MCG-NJU/EMA-VFI",
        LicenseName = "Apache-2.0",
        LicenseUrl = "https://github.com/MCG-NJU/EMA-VFI/blob/main/LICENSE",
        SourceDescription = "Dynamic-shape ONNX export (opset 17) of the official WAS EMA-VFI Small weights (ours_small); upstream project MCG-NJU/EMA-VFI.",
        ProviderSupport = "CPU validated · DirectML unverified",
        VerificationStatus = "CPU inference verified; DirectML unverified",
        InputDescription = "Single BGR float32 NCHW input [1,6,H,W] concatenating two frames, plus a fixed timestep of 0.5; height and width must be multiples of 64",
        OutputDescription = "One BGR float32 NCHW midpoint frame",
        SupportsDynamicInput = true,
        SupportsStillImage = false,
        SupportsVideoFrames = true,
        Task = ModelTask.FrameInterpolation,
        InterpolationMidpointOnly = true,
        InterpolationExpectsBgrChannels = true,
        InputSizeMultiple = 64,
        DefaultTileSize = 0,
        Tags = ["Interpolation", "Quality", "Efficient"],
        Notes = "Midpoint-only (2x only) with a fixed 0.5 timestep: only 2x frame-rate conversion is valid. Exported from the official WAS EMA-VFI Small weights as a dynamic-shape ONNX (opset 17); the feeder pads height and width to multiples of 64 and swaps channels to BGR. Used only for frame interpolation; it does not upscale resolution. CPU inference verified; DirectML unverified.",
        SortOrder = 103
    };

    public static readonly IReadOnlyList<ModelDescriptor> All =
    [
        RealEsrganX4Plus, UltraSharp4x, RealEsrganX2Plus, RealEsrganX4PlusAnime, RealEsrganGeneralX4V3,
        RealEsrganGeneralWdnX4V3, RealEsrganAnimeVideoV3, Waifu2xCunet, Waifu2xUpconvAnime, Waifu2xUpconvPhoto,
        RealCuganSe, RealCuganPro, SwinIrRealSrX4, Span4xNomosUni, SwinIrMx4Gan, Span4xKendata,
        ScunetGan, NafnetGoPro, Rife425Lite, RifeV426X2, IfrNetBVimeo, EmaVfiSmall
    ];

    // DOM-08: shared normalization (trim + OrdinalIgnoreCase). Id-only: model
    // descriptors have no alias vocabulary, so FindById-style alias indexing
    // does not apply here.
    public static ModelDescriptor? Find(string? id)
    {
        var value = CatalogLookup.NormalizeId(id);
        return value is null
            ? null
            : All.FirstOrDefault(m => string.Equals(m.Id, value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// DOM-11: first descriptor (in <see cref="All"/> order) whose file name
    /// matches. Several descriptors intentionally share one package file
    /// name (e.g. the waifu2x NCNN zip); use <see cref="FindAllByFileName"/>
    /// when every match is needed. Matching is on the bare file name,
    /// trimmed and OrdinalIgnoreCase.
    /// </summary>
    public static ModelDescriptor? FindByFileName(string? fileName)
    {
        var all = FindAllByFileName(fileName);
        return all.Count > 0 ? all[0] : null;
    }

    /// <summary>All descriptors sharing <paramref name="fileName"/> (DOM-11), in catalog order.</summary>
    public static IReadOnlyList<ModelDescriptor> FindAllByFileName(string? fileName)
    {
        var value = CatalogLookup.NormalizeId(fileName);
        if (value is null) return [];
        var name = Path.GetFileName(value);
        return All.Where(m => string.Equals(Path.GetFileName(m.FileName), name, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
