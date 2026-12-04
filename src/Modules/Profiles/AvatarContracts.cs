using SixLabors.ImageSharp;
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

    public static async Task<MemoryStream> ProcessToWebpAsync(Stream inputStream, CancellationToken ct)
    {
        using var image = await Image.LoadAsync(inputStream, ct);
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
