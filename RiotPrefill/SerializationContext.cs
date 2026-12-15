namespace RiotPrefill
{
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, WriteIndented = true)]
    [JsonSerializable(typeof(ReleaseApiResponse))]
    [JsonSerializable(typeof(PatchlinesResponse))]
    [JsonSerializable(typeof(List<string>))]
    internal sealed partial class SerializationContext : JsonSerializerContext
    {
    }
}