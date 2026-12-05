using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace Qahwa.Modules.Profiles;

public interface IAvatarStorage
{
    bool IsConfigured { get; }
    Task UploadWebpAsync(string objectKey, Stream webpStream, CancellationToken cancellationToken = default);
}

public sealed record AvatarUploadResponse(Guid UserId, string AvatarKey, int AvatarVersion, DateTime UpdatedAt);

public static class AvatarProcessor
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int TargetSize = 256;

    /// <summary>
    /// Decoder allow-list for avatar uploads. TIFF is deliberately NOT registered: the
    /// pipeline only accepts ordinary photo/avatar formats, and omitting the TIFF codecs
    /// makes the ImageSharp TIFF decoder CVEs (GHSA-v76p-62qx-wwq2 heap OOB write,
    /// GHSA-wmxv-xphr-5c9g decode DoS) unreachable on this endpoint. The two TIFF *encoder*
    /// CVEs are unreachable regardless because we only ever encode WebP. See
    /// Directory.Build.props for the NuGet audit suppressions tied to this decision.
    /// </summary>
    private static readonly DecoderOptions DecodeOptions =
        new() { Configuration = BuildDecodeConfiguration() };

    private static Configuration BuildDecodeConfiguration() => new(
        new BmpConfigurationModule(),
        new GifConfigurationModule(),
        new JpegConfigurationModule(),
        new PngConfigurationModule(),
        new WebpConfigurationModule());

    public static async Task<MemoryStream> ProcessToWebpAsync(Stream inputStream, CancellationToken ct)
    {
        using var image = await Image.LoadAsync(DecodeOptions, inputStream, ct);
        image.Mutate(ctx => ctx.Resize(new ResizeOptions
        {
            Size = new Size(TargetSize, TargetSize),
            Mode = ResizeMode.Crop,
        }));

        image.Metadata.ExifProfile = null;
        image.Metadata.IptcProfile = null;
        image.Metadata.XmpProfile = null;

        var output = new MemoryStream();
        await image.SaveAsWebpAsync(output, new WebpEncoder { Quality = 82 }, ct);
        output.Position = 0;
        return output;
    }
}
