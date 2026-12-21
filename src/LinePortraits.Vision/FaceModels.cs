namespace LinePortraits.Vision;

public enum ModelKind { FaceFinder, Landmarks, Parsing, Matting }

/// <summary>
/// A model file the app can use. <see cref="Rank"/> orders the models of one kind from best (1) to worst;
/// "Auto" picks the best one installed.
/// </summary>
public sealed record FaceModel(ModelKind Kind, string Id, string Name, int Rank, string File, string Url,
    string Size, string Licence, string Strengths, string Weaknesses)
{
    public string Path => System.IO.Path.Combine(FaceImportance.ModelsFolder, File);
    public bool Installed => System.IO.File.Exists(Path);
}

/// <summary>Every model the app knows, ranked, and which one a setting picks.</summary>
public static class FaceModels
{
    public const string Auto = "auto";
    public const string Off = "off";

    public static readonly FaceModel[] All =
    [
        // ---- Finding the face: every face feature depends on this.
        new(ModelKind.FaceFinder, "yunet", "YuNet", 1, "face_detection_yunet_2023mar.onnx",
            "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx",
            "233 KB", "MIT",
            "A small neural network (2023): finds turned, tilted, partly shadowed and small faces.",
            "Needs OpenCV's DNN module, which the app already includes."),
        new(ModelKind.FaceFinder, "haar", "Haar cascade", 2, "haarcascade_frontalface_alt2.xml",
            "https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml",
            "541 KB", "BSD (OpenCV)",
            "Fast and dependable on straight-on, evenly lit portraits.",
            "From 2001: misses faces turned more than about 20°, tilted heads and dim or harshly lit photos."),

        // ---- Landmarks: 68 points around the eyes, brows, nose, mouth and jaw.
        new(ModelKind.Landmarks, "lbf", "LBF 68-point", 1, "lbfmodel.yaml",
            "https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml",
            "54 MB", "MIT (model by kurnianggoro)",
            "Places eyes, brows and lips well on front-facing faces.",
            "Less precise on turned faces; the only landmark model the app supports."),

        // ---- Face parsing: skin, features, hair, clothes, background.
        new(ModelKind.Parsing, "resnet34", "BiSeNet ResNet34", 1, "face_parsing_resnet34_v2.onnx",
            "https://github.com/yakhyo/face-parsing/releases/download/weights/resnet34_v2.onnx",
            "94 MB", "MIT code; trained on CelebAMask-HQ (non-commercial)",
            "The larger network: a little more accurate at hair edges, ears and the line between neck and clothes.",
            "About twice as slow as ResNet18 (still around a second)."),
        new(ModelKind.Parsing, "resnet18", "BiSeNet ResNet18", 2, "face_parsing_resnet18_v2.onnx",
            "https://github.com/yakhyo/face-parsing/releases/download/weights/resnet18_v2.onnx",
            "53 MB", "MIT code; trained on CelebAMask-HQ (non-commercial)",
            "Fast, and accurate on clear portraits.",
            "Slightly rougher outlines than ResNet34."),

        // ---- Background matting.
        new(ModelKind.Matting, "modnet", "MODNet", 1, "modnet_portrait_matting.onnx",
            "https://huggingface.co/Xenova/modnet/resolve/main/onnx/model.onnx",
            "26 MB", "Apache-2.0",
            "Separates the whole person from the background, with soft edges in hair.",
            "Made for head-and-shoulders portraits; props in front of the body can be treated as background."),
    ];

    /// <summary>The models of one kind, best first.</summary>
    public static IEnumerable<FaceModel> Ranked(ModelKind kind) => All.Where(m => m.Kind == kind).OrderBy(m => m.Rank);

    public static FaceModel? Best(ModelKind kind) => Ranked(kind).FirstOrDefault(m => m.Installed);

    /// <summary>
    /// The model a setting picks: "auto" (or an unknown or missing model) gives the best installed one;
    /// "off" gives none. Null if none is installed.
    /// </summary>
    public static FaceModel? Pick(ModelKind kind, string? choice)
    {
        if (string.Equals(choice, Off, StringComparison.OrdinalIgnoreCase)) return null;
        var chosen = All.FirstOrDefault(m => m.Kind == kind && string.Equals(m.Id, choice, StringComparison.OrdinalIgnoreCase));
        return chosen is { Installed: true } ? chosen : Best(kind);
    }
}
