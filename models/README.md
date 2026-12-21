# Face models

The face importance map uses the files below. Both projects copy them next to the executable at build time. They are not committed (see `.gitignore`).

Where there is more than one model for a job, the app lists them **best first** under **Face models** (below Importance map), and `--finder` / `--parsing` pick one on the command line. **Auto**, the default, uses the best one installed, so you only need one per job. `LinePortraits.Cli --models` prints the ranking and what is installed.

| Job | Rank | File | Size | Source |
|---|---|---|---|---|
| Finding the face | 1 | `face_detection_yunet_2023mar.onnx` | 233 KB | https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx |
| | 2 | `haarcascade_frontalface_alt2.xml` | 541 KB | https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml |
| 68 landmarks | 1 | `lbfmodel.yaml` | 54 MB | https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml |
| Face parsing (optional) | 1 | `face_parsing_resnet34_v2.onnx` | 94 MB | https://github.com/yakhyo/face-parsing/releases/download/weights/resnet34_v2.onnx |
| | 2 | `face_parsing_resnet18_v2.onnx` | 53 MB | https://github.com/yakhyo/face-parsing/releases/download/weights/resnet18_v2.onnx |
| Background removal (optional) | 1 | `modnet_portrait_matting.onnx` | 26 MB | https://huggingface.co/Xenova/modnet/resolve/main/onnx/model.onnx |

Without a face finder and the landmarks, the app falls back to an edge-density importance map. Without a face-parsing model, it uses the landmarks only. Without the matting model, the Background setting is greyed out and the whole photo is drawn.

Everything, best models first (about 200 MB; leave out the second line of a job to save space):

```powershell
Invoke-WebRequest https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx -OutFile models\face_detection_yunet_2023mar.onnx
Invoke-WebRequest https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml -OutFile models\haarcascade_frontalface_alt2.xml
Invoke-WebRequest https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml -OutFile models\lbfmodel.yaml
Invoke-WebRequest https://github.com/yakhyo/face-parsing/releases/download/weights/resnet34_v2.onnx -OutFile models\face_parsing_resnet34_v2.onnx
Invoke-WebRequest https://github.com/yakhyo/face-parsing/releases/download/weights/resnet18_v2.onnx -OutFile models\face_parsing_resnet18_v2.onnx
Invoke-WebRequest https://huggingface.co/Xenova/modnet/resolve/main/onnx/model.onnx -OutFile models\modnet_portrait_matting.onnx
```

A build copies new model files next to the executables but never removes old ones; delete a model from `bin\...\models` too if you want it gone.

## Finding the face

Every face feature (landmarks, parsing, catchlights, hair strokes) starts from the box around the face, so if this step misses, the drawing falls back to the edge map.

1. **YuNet** ([OpenCV Zoo](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet), MIT, 2023) is a small neural network run by OpenCV's DNN module. It finds turned, tilted, shadowed and small faces. Tested: on a test photo rotated 30°, YuNet found the face and the landmarks followed the tilt; the Haar cascade found nothing.
2. **Haar cascade** (OpenCV, 2001) is fine for straight-on, evenly lit portraits but misses faces turned more than about 20° or tilted.

The landmark model was trained on Haar-shaped boxes, so YuNet's taller box is converted to one: same centre, a square 0.95 × its height. On the three test photos the two finders' boxes then agree to within a few percent.

## Landmarks

LBF 68-point (OpenCV's Facemark LBF, model by kurnianggoro) is the only landmark model supported. It is accurate on front-facing faces and less so on strongly turned ones.

## Face parsing

The face-parsing model labels every pixel as skin, brows, eyes, nose, lips, ears, neck, clothes, hair, hat or background. The importance map then follows the real outline of the face, forehead included, instead of an oval guessed from the landmarks, and hair, ears, neck and clothes each get their own weight instead of all counting as background. Hair strokes need it.

1. **BiSeNet ResNet34**: the larger network, slightly cleaner at hair edges, ears and the neck/clothes line. About 1.0 s a photo on the CPU.
2. **BiSeNet ResNet18**: about 0.8 s. On the three test photos the two give near-identical maps; ResNet34's edges are a touch tidier.

Both are from [yakhyo/face-parsing](https://github.com/yakhyo/face-parsing), MIT-licensed code, run on ONNX Runtime. They were trained on [CelebAMask-HQ](https://github.com/switchablenorms/CelebAMask-HQ), whose own terms allow non-commercial research use only. Check them before any commercial use of drawings made with them. **Off** in the app (or `--parsing off`) uses the landmarks alone. The SegFormer models in that release need a different input/output handling and aren't supported.

## Background removal

The matting model separates the person (face, hair, neck, shoulders, clothes) from everything behind them, with a soft edge through wispy hair. Unlike face parsing, it looks at the whole photo and needs no face to be found.

- It is [MODNet](https://github.com/ZHKKKe/MODNet), Apache-2.0, in the ONNX export from [Xenova/modnet](https://huggingface.co/Xenova/modnet) (SHA-256 `07C308CF…66584DF9`). It runs on ONNX Runtime on the CPU in under a second.
- It is made for portraits: one or two people, head and shoulders. Props held in front of the body may be counted as background.
