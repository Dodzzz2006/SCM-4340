using System.Text.Json;
namespace Training;

public record Rules(Dictionary<string,int> Resources, int MaximumSeats)
{
    public static Rules Load() => JsonSerializer.Deserialize<Rules>(
        File.ReadAllText(Environment.GetEnvironmentVariable("RULES_PATH") ??
            Path.Combine(AppContext.BaseDirectory, "assignment-config.json")), JsonSerializerOptions.Web)!;
    public bool Valid(int seats) => seats >= 1 && seats <= MaximumSeats;
}
