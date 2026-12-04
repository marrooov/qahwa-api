using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Qahwa.Modules.Profiles;

namespace Qahwa.Api.Infrastructure.Storage;

public sealed class R2Options
{
    public const string SectionName = "R2";
    public string AccountId { get; set; } = string.Empty;
    public string BucketName { get; set; } = string.Empty;
    public string AccessKeyId { get; set; } = string.Empty;
    public string SecretAccessKey { get; set; } = string.Empty;
}

public sealed class R2AvatarStorage(IOptions<R2Options> options) : IAvatarStorage
{
    private readonly R2Options _options = options.Value;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.AccountId)
        && !string.IsNullOrWhiteSpace(_options.BucketName)
        && !string.IsNullOrWhiteSpace(_options.AccessKeyId)
        && !string.IsNullOrWhiteSpace(_options.SecretAccessKey);

    public async Task UploadWebpAsync(string objectKey, Stream webpStream, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Cloudflare R2 storage is not configured.");

        var config = new AmazonS3Config
        {
            ServiceURL = $"https://{_options.AccountId}.r2.cloudflarestorage.com",
            ForcePathStyle = true,
        };

        using var client = new AmazonS3Client(
            new BasicAWSCredentials(_options.AccessKeyId, _options.SecretAccessKey),
            config);

        var request = new PutObjectRequest
        {
            BucketName = _options.BucketName,
            Key = objectKey,
            InputStream = webpStream,
            ContentType = "image/webp",
            AutoCloseStream = false,
            DisablePayloadSigning = true,
        };

        await client.PutObjectAsync(request, cancellationToken);
    }
}
