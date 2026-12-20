# Face models

The face importance map needs two files in this folder. Both projects copy them next to the executable at build time.

| File | Source |
|---|---|
| `haarcascade_frontalface_alt2.xml` | https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml |
| `lbfmodel.yaml` (~54 MB) | https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml |

They are not committed (see `.gitignore`). Without them, the app falls back to an edge-density importance map.

```powershell
Invoke-WebRequest https://raw.githubusercontent.com/opencv/opencv/4.x/data/haarcascades/haarcascade_frontalface_alt2.xml -OutFile models\haarcascade_frontalface_alt2.xml
Invoke-WebRequest https://raw.githubusercontent.com/kurnianggoro/GSOC2017/master/data/lbfmodel.yaml -OutFile models\lbfmodel.yaml
```
