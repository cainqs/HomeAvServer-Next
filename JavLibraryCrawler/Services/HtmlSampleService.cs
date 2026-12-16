namespace JavLibraryCrawler.Services;

public class HtmlSampleService
{
    private readonly string _samplesPath;
    private readonly ILogger<HtmlSampleService> _logger;

    public HtmlSampleService(ILogger<HtmlSampleService> logger)
    {
        _samplesPath = Path.Combine(Directory.GetCurrentDirectory(), "Tests", "HtmlSamples");
        Directory.CreateDirectory(_samplesPath);
        _logger = logger;
    }

    public async Task SaveSample(string name, string html)
    {
        var filePath = Path.Combine(_samplesPath, $"{name}.html");
        await File.WriteAllTextAsync(filePath, html);
        _logger.LogInformation("Saved HTML sample: {Name} to {Path}", name, filePath);
    }

    public string? LoadSample(string name)
    {
        var filePath = Path.Combine(_samplesPath, $"{name}.html");
        if (File.Exists(filePath))
        {
            return File.ReadAllText(filePath);
        }
        return null;
    }

    public List<string> GetSampleNames()
    {
        return Directory.GetFiles(_samplesPath, "*.html")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n != null)
            .Cast<string>()
            .ToList();
    }
}