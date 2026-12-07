using System;
using System.Collections.Generic;
using System.IO;
using Application.Exceptions;
using Microsoft.AspNetCore.Http;

namespace Application.Services.ImageServices
{
    public static class ImageUploadValidator
    {
        public const long DefaultMaxFileSizeBytes = 3 * 1024 * 1024; // 3 MB
        public const int DefaultMaxImagesPerBatch = 5;

        public static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg",
            ".jpeg",
            ".png",
            ".webp"
        };

        public static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg",
            "image/png",
            "image/webp"
        };

        private static string AllowedTypesDescription => ".jpg, .jpeg, .png, .webp (image/jpeg, image/png, image/webp)";

        public static string? ValidateBatchCount(int count, int maxImagesPerBatch = DefaultMaxImagesPerBatch)
        {
            if (count <= 0)
            {
                return "At least one image is required.";
            }

            if (count > maxImagesPerBatch)
            {
                return $"Too many images in a single request. Maximum is {maxImagesPerBatch} images per upload.";
            }

            return null;
        }

        public static string? ValidateFormFile(IFormFile? file, long maxFileSizeBytes = DefaultMaxFileSizeBytes)
        {
            if (file == null || file.Length == 0)
            {
                return "Image file is required and cannot be empty.";
            }

            long maxMb = Math.Max(1, maxFileSizeBytes / (1024 * 1024));
            if (file.Length > maxFileSizeBytes)
            {
                return $"File size exceeds the maximum allowed limit of {maxMb} MB per image. Allowed types: {AllowedTypesDescription}.";
            }

            string extension = Path.GetExtension(file.FileName) ?? string.Empty;
            if (!AllowedExtensions.Contains(extension))
            {
                return $"Invalid file extension '{extension}'. Allowed types: {AllowedTypesDescription} (max {maxMb} MB).";
            }

            if (string.IsNullOrWhiteSpace(file.ContentType) || !AllowedContentTypes.Contains(file.ContentType))
            {
                return $"Invalid content type '{file.ContentType}'. Allowed types: {AllowedTypesDescription} (max {maxMb} MB).";
            }

            using var stream = file.OpenReadStream();
            string? detectedType = DetectImageTypeFromMagicBytes(stream);
            if (detectedType == null || !DoesMagicMatchDeclared(extension, file.ContentType, detectedType))
            {
                return $"File content does not match the declared image type '{extension}'. Allowed types: {AllowedTypesDescription} (max {maxMb} MB).";
            }

            return null;
        }

        public static void ValidateStreamMagicBytes(Stream stream, string originalFileName)
        {
            string? detectedType = DetectImageTypeFromMagicBytes(stream);
            if (detectedType == null)
            {
                throw new ImageValidationException(
                    $"Unsupported image format. Only JPEG, PNG, and WebP are allowed ({AllowedTypesDescription}).");
            }

            string extension = Path.GetExtension(originalFileName) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(extension) && !DoesExtensionMatchType(extension, detectedType))
            {
                throw new ImageValidationException(
                    $"Unsupported image format: file extension '{extension}' does not match detected content ({detectedType}).");
            }
        }

        public static string? DetectImageTypeFromMagicBytes(Stream stream)
        {
            if (stream == null)
            {
                return null;
            }

            long originalPosition = stream.CanSeek ? stream.Position : 0;
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            Span<byte> header = stackalloc byte[12];
            int totalRead = 0;
            while (totalRead < header.Length)
            {
                int read = stream.Read(header.Slice(totalRead));
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }

            if (stream.CanSeek)
            {
                stream.Position = originalPosition;
            }

            if (totalRead >= 3 &&
                header[0] == 0xFF &&
                header[1] == 0xD8 &&
                header[2] == 0xFF)
            {
                return "image/jpeg";
            }

            if (totalRead >= 8 &&
                header[0] == 0x89 &&
                header[1] == 0x50 &&
                header[2] == 0x4E &&
                header[3] == 0x47 &&
                header[4] == 0x0D &&
                header[5] == 0x0A &&
                header[6] == 0x1A &&
                header[7] == 0x0A)
            {
                return "image/png";
            }

            if (totalRead >= 12 &&
                header[0] == (byte)'R' &&
                header[1] == (byte)'I' &&
                header[2] == (byte)'F' &&
                header[3] == (byte)'F' &&
                header[8] == (byte)'W' &&
                header[9] == (byte)'E' &&
                header[10] == (byte)'B' &&
                header[11] == (byte)'P')
            {
                return "image/webp";
            }

            return null;
        }

        private static bool DoesMagicMatchDeclared(string extension, string contentType, string detectedMime)
        {
            if (!string.Equals(contentType, detectedMime, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return DoesExtensionMatchType(extension, detectedMime);
        }

        private static bool DoesExtensionMatchType(string extension, string detectedMime) =>
            detectedMime switch
            {
                "image/jpeg" => extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase),
                "image/png" => extension.Equals(".png", StringComparison.OrdinalIgnoreCase),
                "image/webp" => extension.Equals(".webp", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
    }
}
