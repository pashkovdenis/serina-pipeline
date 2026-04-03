namespace Serina.Semantic.Ai.Pipelines.Utils
{
    public static class VisionUtils
    {
        private static readonly HttpClient HttpClient = new();

        public static string ConvertImageToDataUri(string imagePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);

            byte[] imageBytes = imagePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? HttpClient.GetByteArrayAsync(imagePath).GetAwaiter().GetResult()
                : File.ReadAllBytes(imagePath);

            string mimeType = GetMimeType(imagePath);
            string base64String = Convert.ToBase64String(imageBytes);

            return $"data:{mimeType};base64,{base64String}";
        }

        public static string GetMimeType(string filePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

            var path = Uri.TryCreate(filePath, UriKind.Absolute, out var uri) && uri.IsAbsoluteUri
                ? uri.AbsolutePath
                : filePath;

            string extension = Path.GetExtension(path).ToLowerInvariant();
            return extension switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".bmp" => "image/bmp",
                ".webp" => "image/webp",
                _ => "application/octet-stream",
            };
        }
    }
}
