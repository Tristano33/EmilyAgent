namespace Emily.Models;

/// <summary>Proveedor de modelos: solo URL, API Key, nombre del modelo y etiqueta.</summary>
public sealed class ModelProfile
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string BaseUrl { get; set; } = AppSettings.DefaultBaseUrl;
    public string Model { get; set; } = AppSettings.DefaultModel;
    public string ApiKey { get; set; } = "";

    public ModelProfile Clone() => new()
    {
        Id = Id,
        Label = Label,
        BaseUrl = BaseUrl,
        Model = Model,
        ApiKey = ApiKey
    };
}
