# Face models

The face importance map uses the files below. Both projects copy them next to the executable at build time. They are not committed (see `.gitignore`).

| File | Needed for | Source |
|---|---|---|
| `haarcascade_frontalface_alt2.xml` | finding the face | https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml |
| `lbfmodel.yaml` (~54 MB) | 68 face landmarks | https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml |
| `face_parsing_resnet18_v2.onnx` (~53 MB) | face parsing (optional) | https://github.com/yakhyo/face-parsing/releases/download/weights/resnet18_v2.onnx |

Without the first two, the app falls back to an edge-density importance map. Without the face-parsing model, it uses the landmarks only.

```powershell
Invoke-WebRequest https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml -OutFile models\haarcascade_frontalface_alt2.xml
Invoke-WebRequest https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml -OutFile models\lbfmodel.yaml
Invoke-WebRequest https://github.com/yakhyo/face-parsing/releases/download/weights/resnet18_v2.onnx -OutFile models\face_parsing_resnet18_v2.onnx
```

## Face parsing

The face-parsing model labels every pixel as skin, brows, eyes, nose, lips, ears, neck, clothes, hair, hat or background. The importance map then follows the real outline of the face, forehead included, instead of an oval guessed from the landmarks, and hair, ears, neck and clothes each get their own weight instead of all counting as background.

- It is a BiSeNet (ResNet18) model from [yakhyo/face-parsing](https://github.com/yakhyo/face-parsing), MIT-licensed. It runs on ONNX Runtime on the CPU, in about a second.
- It was trained on [CelebAMask-HQ](https://github.com/switchablenorms/CelebAMask-HQ), whose own terms allow non-commercial research use only. Check them before any commercial use of drawings made with it.
- The app also looks for `face_parsing_resnet34_v2.onnx` (same release, ~94 MB, slightly more accurate), but that one hasn't been tested. The SegFormer models in that release need a different input/output handling and aren't supported.
