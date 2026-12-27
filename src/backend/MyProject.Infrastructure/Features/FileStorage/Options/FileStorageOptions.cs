using System.ComponentModel.DataAnnotations;

namespace MyProject.Infrastructure.Features.FileStorage.Options;

/// <summary>
/// Configuration options for S3-compatible file storage (RustFS locally, any S3-compatible service in production).
/// </summary>
public class FileStorageOptions : IValidatableObject
{
    /// <summary>
    /// The configuration section name.
    /// </summary>
    public const string SectionName = "FileStorage";

    /// <summary>
    /// The S3-compatible endpoint URL (e.g. <c>http://storage:9000</c> for RustFS).
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string Endpoint { get; init; } = string.Empty;

    /// <summary>
    /// The access key for S3 authentication.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string AccessKey { get; init; } = string.Empty;

    /// <summary>
    /// The secret key for S3 authentication.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string SecretKey { get; init; } = string.Empty;

    /// <summary>
    /// The bucket name for storing files.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string BucketName { get; init; } = string.Empty;

    /// <summary>
    /// The AWS region (only required for AWS S3, not RustFS or most S3-compatible services).
    /// </summary>
    public string? Region { get; init; }

    /// <summary>
    /// Whether to use SSL/TLS for the S3 connection.
    /// </summary>
    public bool UseSSL { get; init; }

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // The S3 client uses the explicit service URL. The flag cannot upgrade a plaintext URL.
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && (UseSSL || uri.Scheme != Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            yield return new ValidationResult(
                "Provide an HTTP(S) storage endpoint without credentials. Use HTTPS when UseSSL is enabled.",
                [nameof(Endpoint)]);
        }
    }
}
