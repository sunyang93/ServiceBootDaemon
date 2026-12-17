using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Semver;
using ServiceBootDaemon.Models;
using ServiceBootDaemon.Options;

namespace ServiceBootDaemon.Services
{
    public sealed class S3ObjectLocator(
        IAmazonS3 s3Client,
        IOptions<S3Options> options)
    {
        public async Task<ArtifactObject?> FindLatestAsync(CancellationToken cancellationToken)
        {
            var settings = options.Value;
            var prefix = ArtifactKeyParser.NormalizePrefix(settings.Prefix);
            var listPrefix = prefix + "/";
            var candidates = new List<ArtifactObject>();

            string? continuationToken = null;
            do
            {
                var request = new ListObjectsV2Request
                {
                    BucketName = settings.Bucket,
                    Prefix = listPrefix,
                    Delimiter = "/",
                    ContinuationToken = continuationToken,
                };

                var response = await s3Client.ListObjectsV2Async(request, cancellationToken);

                if (response.S3Objects is not null)
                {
                    foreach (var s3Object in response.S3Objects)
                    {
                        if (string.IsNullOrEmpty(s3Object.Key))
                        {
                            continue;
                        }

                        if (ArtifactKeyParser.TryParse(s3Object.Key, prefix, out var artifact) && artifact is not null)
                        {
                            candidates.Add(artifact with
                            {
                                Size = s3Object.Size ?? 0,
                                LastModified = s3Object.LastModified,
                            });
                        }
                    }
                }

                continuationToken = response.IsTruncated == true
                    ? response.NextContinuationToken
                    : null;
            }
            while (!string.IsNullOrEmpty(continuationToken));

            if (candidates.Count == 0)
            {
                return null;
            }

            // 按语义化版本优先级降序；同一版本同时存在 zip 和 7z 时优先选择 zip。
            return candidates
                .OrderByDescending(c => c.Version, SemVersionPrecedenceComparer.Instance)
                .ThenBy(c => CompressionPriority(c.Compression))
                .ThenBy(c => c.Key, StringComparer.Ordinal)
                .First();
        }

        private static int CompressionPriority(string compression)
        {
            return compression switch
            {
                "zip" => 0,
                "7z" => 1,
                _ => int.MaxValue,
            };
        }

        private sealed class SemVersionPrecedenceComparer : IComparer<SemVersion>
        {
            public static readonly SemVersionPrecedenceComparer Instance = new();

            public int Compare(SemVersion? x, SemVersion? y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;
                return SemVersion.ComparePrecedence(x, y);
            }
        }
    }
}
