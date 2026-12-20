# Line Portraits

A Windows desktop app that redraws a portrait photo as **one continuous line per pen**, ready for a pen plotter (AxiDraw). It is inspired by the work of Spongenuity (Samer Dabra). In mono mode it draws with one black pen; in CMYK mode it draws four separate lines, plotted cyan, magenta, yellow, then black.

The line is a momentum-driven random walk. It scribbles densely where the image is dark and sweeps across light areas, and it stops on its own once the drawing is complete. A face importance map puts finer detail into the eyes, brows and mouth, and keeps the catchlights in the eyes white.

## Quick start

1. Download the face models into `models/`. See [models/README.md](models/README.md). Without them the app falls back to an edge-density map.
2. Build and run:

   ```powershell
   dotnet run --project src/LinePortraits.App
   ```

3. Open a photo (Ctrl+O, or drop a file on the window). Adjust the sliders; with auto-regenerate on, the drawing updates half a second after each change.
4. Press **Replay** to watch the line build up, then **Export SVG + log** (Ctrl+S).

Requires the .NET 9 SDK on Windows.

## Projects

| Project | What it does |
|---|---|
| `LinePortraits.Core` | The engine, with no dependencies: walker, CMYK separation, ink-multiply preview renderer, SVG export, seeding |
| `LinePortraits.Vision` | OpenCvSharp: photo loading, face landmarks (Haar + FacemarkLBF, 68 points), importance map, catchlights, overlays |
| `LinePortraits.App` | WPF window: sliders, replay, Drawing / Photo / Importance views, thumbnail test, export |
| `LinePortraits.Cli` | Batch and reproducible renders without the window |

## How the walker works

At each step, with *d* = un-inked darkness under the pen and *w* = importance × legibility:

- **Step length:** short in dark areas, long in light areas (*Light-area stride*), and shorter again where *w* is high.
- **Turning:** smoothed random turning (*Turn noise*, *Momentum*). It is agitated in dark areas and settles in light ones (*Light damping*), so the line scribbles in shadows and sweeps across highlights.
- **Steering:**
  - towards nearby un-inked darkness (*Attraction*)
  - along image edges in important areas (*Edge following*)
  - towards the next area to visit once the current one is used up
- **Containment:** inside a dark area that still needs ink, the line turns back at the edge instead of looping out over the lighter surroundings (*Containment*). This stops small dark features such as pupils from spreading.
- **Curl limits:** no circle tighter than a minimum radius, and after about one full loop the curl reverses into an S-bend, so the line doesn't lap the same circle.
- **Coverage:** each pass erases darkness from a coverage buffer, so the line moves on instead of digging in.
  - The amount erased per pass comes from the physical pen width and paper size. At *Density* = 1, the plotted tone matches the photo.
  - Overlapping passes saturate like real ink, so deep darks take proportionally more passes.
  - Important areas erase more slowly, so they get revisited.
- **Face budget:** the choice of where to go next is weighted so that roughly *Face budget* of the line falls inside the face. Each pen's budget is capped by its own share of darkness in the face, so a pen whose face darkness is just the pupils doesn't keep shuttling to them.
- **Catchlights:** small bright highlights in each eye are found relative to their surroundings. The line steers around them, keeping a white spot at least *Catchlight size* across.
- **Stopping:** when the remaining darkness falls below *Stop at remaining*, or *Max path length* is spent.

## Reproducibility

Every drawing is seeded from the **seed message**: the same photo, settings and message always produce the same drawing, and a different message gives a different one.

**Export SVG + log** writes three files side by side:

- `.svg`: millimetres, one Inkscape layer per pen, named `1-cyan`, `2-magenta`, …
- `.json`: the plot log, with the seed text and every setting
- `.png`: the preview

**Load settings…** accepts either a settings file or a plot log, so any past plot can be recreated.

## Command line

```powershell
dotnet run --project src/LinePortraits.Cli -- photo.jpg --seed "hello" --mode cmyk --out out\hello
```

| Option | Meaning |
|---|---|
| `--seed "text"` | Seed message (default: the file name) |
| `--mode mono\|cmyk` | Colour mode |
| `--settings file.json` | Settings file saved by the app |
| `--importance face\|edges\|none\|map.png` | Importance source |
| `--strength 0..1` | Legibility dial |
| `--out name` | Output base name |
| `--scale n` | Preview pixels per working pixel |

## Known limitations

- The skin around the eyes still comes out darker than the photo. On the test photo, the band just above each pupil was 78–81% ink against 51–68% in the photo. That's because the eyes are only a few loop-widths across. The pupils themselves now match the photo's tone and no longer fill solid.
- Small rings are sometimes traced over and over, mostly in dense areas such as hair. The lap limit reduces them but doesn't remove them.
- The face budget biases where the line goes next but doesn't enforce the share. Each pen's budget is also capped by how much of its darkness is in the face.
- Hair is not separated from the background, so it gets the background importance.
- The Haar face detector handles front-facing portraits only. Profiles fall back to the edge-density map.
- The preview shows ink as multiplied colour. Real fineliner inks differ, so test them against the screen.
