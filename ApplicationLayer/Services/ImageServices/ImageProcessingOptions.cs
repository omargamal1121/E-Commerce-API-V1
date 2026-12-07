namespace Application.Services.ImageServices
{
    public class ImageProcessingOptions
    {
        public const string SectionName = "Images";

        public bool EnableProcessing { get; set; } = false;

        public long MaxFileSizeBytes { get; set; } = 3 * 1024 * 1024; // 3 MB

        public int MaxImagesPerBatch { get; set; } = 5;
    }
}
