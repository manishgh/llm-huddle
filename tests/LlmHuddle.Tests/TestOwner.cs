namespace LlmHuddle.Tests;

internal static class TestOwner
{
    /// <summary>Sends requests the way Huddle's own page does.</summary>
    public static void AsOwner(this HttpClient http)
    {
        http.DefaultRequestHeaders.Add("X-Huddle-Desktop", "1");
        http.DefaultRequestHeaders.Add("Origin", http.BaseAddress!.GetLeftPart(UriPartial.Authority));
    }
}
