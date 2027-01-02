using System.Text.Json;
using System.Text.Json.Serialization;

namespace UpscalerApp;

public class Settings
{
    public string? Model { get; set; }  // имя файла
    public string Size { get; set; } = "";      // см. OutputSize
    public bool Upscale { get; set; } = true;   // эффект «Увеличение» включён
    public string Exact { get; set; } = "4K";   // выбор в списке «Точно»
    public int CustomSide { get; set; } = 3000;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Scale { get; set; }             // из старых настроек: 2 или 4
    public string Format { get; set; } = "png";
    public int Quality { get; set; } = 95;      // JPG и WEBP
    public int Strength { get; set; } = 100;    // сила обработки, %
    public string Meta { get; set; } = "all";   // данные о съёмке: all, no_gps, none
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? KeepLocation { get; set; }     // из старых настроек: false - без места
    public string Naming { get; set; } = "size";    // имя результата: size, model, custom
    public string CustomSuffix { get; set; } = "_big";
    public string Theme { get; set; } = "dark";     // dark, light, system
    public bool OpenWhenDone { get; set; }
    [JsonIgnore]
    public bool ShutDownWhenDone { get; set; }  // только на один раз, на диск не пишется
    public bool ToFolder { get; set; }
    public string? Folder { get; set; }
    public string Compare { get; set; } = "Slider";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }

    [JsonIgnore]
    public string Suffix => Naming switch { "model" => "_{size}_{model}", "custom" => CustomSuffix, _ => "_{size}" };

    static string FilePath => Path.Combine(App.Root, "settings.json");

    public static Settings Load()
    {
        Settings s;
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { s = new(); }
        if (s.Size == "") s.Size = s.Scale == 2 ? "2x" : "4x";
        if (s.Size == OutputSize.AsIs) (s.Size, s.Upscale) = ("4x", false);
        s.Scale = null;
        if (s.KeepLocation == false) s.Meta = "no_gps";
        s.KeepLocation = null;
        s.Strength = Math.Clamp(s.Strength, 10, 100);
        s.Quality = Math.Clamp(s.Quality, 60, 100);
        return s;
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log(e); }
    }
}
