# Line Portraits

A Windows desktop app that redraws a portrait photo as **one continuous line per pen**, ready for a pen plotter (AxiDraw). It is inspired by the work of Spongenuity (Samer Dabra). In mono mode it draws with one black pen; in CMYK mode it draws four separate lines, plotted cyan, magenta, yellow, then black. Minimal mode draws only the lines and deep shadows that make the likeness, in one black line.

The line is a momentum-driven random walk. It scribbles densely where the image is dark and sweeps across light areas, and it stops on its own once the drawing is complete. A face importance map puts finer detail into the eyes, brows and mouth, and keeps the catchlights in the eyes white.

## Quick start

1. Download the face models into `models/`. See [models/README.md](models/README.md), which ranks them best first. Without them the app falls back to an edge-density map.
2. Build and run:

   ```powershell
   dotnet run --project src/LinePortraits.App
   ```

3. Open a photo (Ctrl+O, or drop a file on the window). The main sliders are at the top of the panel, and the rest are in the sections below; with **Redraw on every change** ticked, the drawing updates half a second after each change. Hover over a setting to see what lowering or raising it does; click its name, or press **F1**, for the full help, including a getting-started guide.
4. Press **Estimate tone settings** to have the app find tone settings that match the photo (a few minutes; **Undo estimate** goes back).
5. Press **Simulate plot** to watch the AxiDraw draw it and see how long it will take, then **Export SVG…** (Ctrl+S).

Requires the .NET 9 SDK on Windows.

## Projects

| Project | What it does |
|---|---|
| `LinePortraits.Core` | The engine, with no dependencies: walker, CMYK separation, ink-multiply preview renderer, SVG export, seeding |
| `LinePortraits.Vision` | OpenCvSharp and ONNX Runtime: photo loading, Minimal mode, face landmarks (Haar + FacemarkLBF, 68 points), face parsing (skin, features, hair, clothes), background matting (MODNet), importance map, catchlights, overlays, proof booklet writer (PDF and HTML) |
| `LinePortraits.App` | WPF window: sliders, replay, Drawing / Photo / Importance views, thumbnail test, export, help. Every slider's range and help text lives in `Parameters.cs` (in Core), which also builds the Help window and the proof booklet's pages. |
| `LinePortraits.Cli` | Batch and reproducible renders without the window |

## How the walker works

At each step, with *d* = un-inked darkness under the pen and *w* = importance × legibility:

- **Step length:** short in dark areas, long in light areas (*Light-area stride*), and shorter again where *w* is high.
- **Turning:** smoothed random turning (*Turn noise*, *Momentum*). It is agitated in dark areas and settles in light ones (*Light damping*), so the line scribbles in shadows and sweeps across highlights.
- **Steering:**
  - towards nearby un-inked darkness (*Attraction*)
  - along image edges in important areas (*Edge following*)
  - towards the next area to visit once the current one is used up
- **Travel:** a trip to the next area avoids pale paper, meaning places where this pen has no darkness to draw.
  - When choosing where to go, a target whose straight route crosses pale paper scores lower, as does an area the line has already been sent back to several times.
  - On the way there, the line bends towards this pen's darkness.
  - Without this, a thin pale strip between two dark areas (an eyelid between brow and eye) gets crossed on every trip between them.
- **Containment** (*Containment*):
  - Inside a dark area that still needs ink, the line turns back at the edge instead of looping out over the lighter surroundings. This stops small dark features such as pupils from spreading.
  - While working an area, even one already inked, the line also turns back before stepping onto skin with less than 60% of the darkness where it is. This keeps thin lighter strips, such as an eyelid between brow and eye, from collecting the loops on both sides.
- **Curl limits:** no circle tighter than a minimum radius, and after about one full loop the curl reverses into an S-bend, so the line doesn't lap the same circle.
- **Coverage:** each pass erases darkness from a coverage buffer, so the line moves on instead of digging in.
  - The amount erased per pass comes from the physical pen width and paper size. At *Density* = 1, the plotted tone matches the photo.
  - Overlapping passes saturate like real ink, so deep darks take proportionally more passes.
  - Important dark features (pupils, nostrils, the lip line) erase more slowly, so they get revisited. Pale skin in the face doesn't, so eyelids aren't over-inked.
- **Face budget:** the choice of where to go next is weighted so that roughly *Face budget* of the line falls inside the face. Each pen's budget is capped by its own share of darkness in the face, so a pen whose face darkness is just the pupils doesn't keep shuttling to them.
- **Hair** (*Hair flow*, needs the face-parsing model): in hair, the curl and the pull towards nearby darkness fade out, and the line runs along the strands instead. Strand directions come from the full-resolution photo (a smoothed structure tensor of its fine gradients), where single hairs are still visible. Trips across hair follow the strands only where they head towards the target, so the line doesn't circle it.
- **Form** (*Form flow*): outside the hair, the line follows the form of the face and body: the direction of constant brightness, from the photo's structure tensor smoothed at two broad scales, so it runs along the cheek, round the nose and down the neck. Along that direction the random turning is mostly taken back and the curl dies away, so the line runs in long strokes; across it, the curl is kept, so the line turns back and the next stroke lies beside the last. Small dark features (pupils, nostrils, mouth corners) keep their tight loops, or their darkness would be carried out into blobs.
- **Trips** (*Hide trips*): when the best next area lies across bare paper, the pen plans the cheapest way to everywhere that still needs ink, with bare paper costing far more than existing tone or an earlier line. It picks what it can reach under cover, follows the planned way, and drops scraps that need less ink than the trip would leave on bare paper. Ways are varied, and avoid places that already have too much ink, so they don't wear a groove.
- **Muted colours** (*Colour strength*, CMYK): whatever is grey in a colour goes to the black pen, and eyes, lips and fair hair are mostly grey in a photo's numbers. Colours with a clear hue get more of it and less black, most in lips and hair; greys and near-blacks stay. Irises are too close to grey to stretch, so the balance of blue and red picks blue, green or brown for both eyes. Pens also space their lines further apart where a tone is fainter than one pass. Tone error is measured against the photo with these colours.
- **Open and close work** (*Line variety*, needs a face): outside the face and hair the line works in long strokes, each with its own slight bend, that run on until they reach the edge of an area. Each counts for more ink there, so they lie further apart. In the face the steps and loops are a little smaller.
- **Similar tones** (*Tone separation*): before drawing, each point of the person is compared with the average brightness around it, at the scale of the face's forms, and the difference is stretched, so jaw and neck or nose and cheek don't merge into one grey. It acts mostly on the middle tones, so light skin isn't bleached and dark hair doesn't fill in. Averages are taken inside the person only, which avoids a halo against the background.
- **Features** (*Feature detail*, needs a face): before drawing, the contrast around the eyes, nostrils and mouth is raised, so they stand out from the skin. Once the tone is done, the darkest pen finishes by going over the dark lines the photo has there (lids, lip line, nostrils), found as crests of darkness and followed as strokes, up to four or five passes on the strongest. It finishes one feature before moving to the next, and travels between them under existing shading where it can, so it is still one continuous line.
- **Catchlights:** small bright highlights in each eye are found relative to their surroundings. The line steers around them, keeping a white spot at least *Catchlight size* across.
- **Stopping:** when the remaining darkness falls below *Stop at remaining*, or *Max path length* is spent.

## Minimal mode

**Minimal**, next to Mono and CMYK (`--mode minimal` on the command line), keeps what carries the likeness and leaves lit skin as bare paper. It doesn't use the walker, and doesn't try to match the photo's tone:

1. **Ink map.** The face parts and landmarks say where everything is; the photo itself says what to draw: lines (darker than what is right beside them), dark shapes (darker than their wider surroundings) and deep shadows, with the exposure judged from the face's own range. Hair is judged by its own lights and darks, so fair and grey hair get strands too. Clothes get a collar and an outline; the background is never drawn.
2. **Strokes.** Evenly spaced strokes follow the edges in the features and the form or strands elsewhere, closer together where there is more ink. The spacing follows the pen width.
3. **Bridges.** Separate marks are connected along the natural lines of a face: side of the nose, smile line, edge of the lips, jaw. Marks not worth their connection are dropped.
4. **One line.** The strokes are ordered to keep the travel between them short, joined with round turns, and smoothed, least at the eyes.

*Detail* is its only setting, from the fewest marks to soft shading on the cheeks. It needs a face and the face-parsing model, and always works at 1500 px. Nothing in it is random, so the seed message has no effect; advice, analysis, *Estimate tone settings* and the booklet compare tones, so they are for Mono and CMYK. At A4 with a 0.2 mm pen the six test photos took 5–18 m of line and an estimated 2–6 minutes to plot. The code is in `MinimalPortrait.cs` in Vision.

## Estimating tone settings

**Estimate tone settings** (and `--estimate` on the command line) searches the tone settings for the open photo:

- **Score:** the drawing is rendered with the real pen width, and in each region its mean darkness is compared with the photo's. The regions are pupils, eyelids, brows, mouth and face skin, then hair, neck/clothes, background and the whole picture, weighted in that order of importance. With no face found, a 3×3 grid is used. The tone error is the weighted root-mean-square miss in percentage points.
- **Search:** *Density* (extended further if the best value is at the end of the range), then *Darkness gamma* × *Light cutoff*, then *Density* again, then *Face budget*. About 18 drawings in all, rendered in parallel, so at the default fine-line settings it takes about 1–2 minutes (mono) to 4–5 minutes (CMYK) on 16 cores.
- **Only tone settings are changed.** Style settings (Turn noise, Momentum, Hair flow…) have no right answer to measure.
- **It uses one seed**, so differences of a point or so between candidates are noise.

On the test photos (CMYK, seed "hello"):

| Photo | Tone error before → after | Changes |
|---|---|---|
| Older woman, plum hair | 4.5 → 3.4 | Density 1.0 → 1.75; face 51% → 56% against 56% |
| Mono, same photo | 4.7 → 2.5 | Density 1.36, gamma 1.95, cutoff 0.13 |
| Young man, beard, light background (seed = file name) | 7.7 → 4.4 | Density 1.54, gamma 1.12; face 25% → 31% against 37%, hair 75% against 71% |

What is left is mostly a trade-off between regions that these settings can't separate: on the second photo, more ink for the pale skin also overdarkens the hair and shirt. *Density* is capped at 2: without the cap it climbed to 3 on that photo, filling the hair and shirt in solid black (the score can't see lost texture) and lengthening the plot, and it still scored worse (5.5) than the capped search.

## Closer to Spongenuity: fine line and form flow

Spongenuity's CMYK portraits are built from many fine, overlapping strokes that follow the form of the face. Two things get close to that, and both are the defaults:

- **Form flow** turns the round loops into long strokes that wrap round the face, and **Long strokes** (default 0.5) keeps those strokes unbroken for longer: at 0.5 half of the line is in strokes over about 6-8 cm on A3, against 4-6 cm at 0. Near 1 they sweep further still, but gather along folds and creases, which exaggerates them.
- **A fine pen and more line:** a 0.2 mm pen (Sakura Pigma Micron 005, which comes in cyan, magenta, yellow and black), working size 1000, coverage radius 2.2 and max path length 1200. At this width the four colours mix optically into natural skin tones instead of reading as separate red and yellow loops.

On the Mum test photo, CMYK, A4 with a 1.5 cm border:

| Settings | Line | Plot time at 25% speed |
|---|---|---|
| Earlier default: 0.35 mm pen, working size 700, coverage radius 2, max path 700 | 231 m | 1 h 21 min |
| **Default:** 0.2 mm pen, working size 1000, coverage radius 2.2, max path 1200 | 342 m | 2 h 02 min |
| Default after *Estimate tone settings* (Density 1.76) | 496 m | 2 h 57 min |
| Finest: 0.1 mm pen, working size 1200, coverage radius 2.5, max path 1500 | 545 m | 3 h 18 min |

The trade-offs:

- **Time.** Plots take two to three times as long; a higher *Pen-down speed* shortens them, if your pens keep up. Each drawing takes about twice as long to generate, and *Estimate tone settings* about 4–5 minutes in CMYK.
- **Tone.** With the fine pen, drawings at Density 1 come out lighter than the photo (Mum's face 45% ink against 56%). *Estimate tone settings* fixes this, usually by raising Density.
- **A thick pen hides the strokes.** With a 0.35 mm pen or wider, Form flow changes little; lower the working size and max path length too, or the drawing takes far longer than it needs to.

Settings files and plot logs saved earlier keep their own pen and sizes, and load with Form flow, Long strokes, Feature detail, Tone separation, Hide trips, Line variety or Colour strength at 0 if they predate them. (Later fixes to the line itself, such as the orbit check, do change redrawn versions.)
## Removing the background

With the optional matting model installed (see `models/README.md`), the **Background** setting (under Tone) fades the photo's background towards white paper before drawing: 1 draws it as photographed, 0 removes it, and values in between leave a lighter trace. It follows the matte's soft edge, so wispy hair fades out rather than being cut. The Photo view shows the photo as it will be drawn, the tone error and *Estimate tone settings* compare the drawing against that, and the proof booklet gives it a page.

At 0 the person's outline is also a wall: the line turns back inside it or slides along it, so no loops or trips stray onto the empty paper. The one exception is a photo with two people who don't touch, where the line has to cross between them.

It matters most for dark or busy backgrounds. On a test image (the young man's photo placed on a dark, mottled backdrop), removing the background cut the line from 111 m to 40 m and the plot from 41 to 15 minutes. On the three studio test photos, whose backgrounds are already pale, it changes little. The default is 1, so settings files and plot logs from before reproduce the same drawings.

## Choosing face models

In the **Face** section, under **Importance map**, **Face models** lists the models for each job, best first, with any that are not installed greyed out: **Face finder** (YuNet, then the Haar cascade) and **Face parsing** (BiSeNet ResNet34, then ResNet18, or Off for landmarks only). **Auto**, the default, uses the best installed. Hover over a model for its strengths and weaknesses. The choice is saved with your settings and kept by Defaults, and the plot log records which models drew each portrait. [models/README.md](models/README.md) explains the ranking.

## Paper, pen and plotter

- **Paper:** pick a standard size (A5–A1, US Letter, Legal, Tabloid, 5×7, 8×10, 9×12 and 11×14 in, 20 and 30 cm squares) and portrait or landscape; the width and height sliders follow, or move them for a custom size. The preview shows the whole sheet, with the border as a dashed line.
- **Border (cm):** blank paper between the edge of the sheet and the drawing, on the tighter side. Leave room for tape or clips.
- **Pen:** pick from about 30 pens that fit an AxiDraw holder: Sakura Pigma Micron, Staedtler Pigment Liner, Uni Pin, Copic Multiliner, Faber-Castell Pitt, the colour fineliners that come in cyan, magenta, yellow and black (Stabilo point 88, Staedtler triplus, Faber-Castell Grip Finepen), Pilot V5/V7 and G-2, Sakura Gelly Roll, Uni-ball Signo and Sharpie. Each sets the pen width to the pen's typical line on smooth paper. These are approximate: makers' sizes are nominal, fibre tips spread on soft paper, and gel lines thin out at speed, so measure a test plot if the tone matters.
- **Plotter:** your AxiDraw model (V3/SE A4, A3, XLX, SE/A2, SE/A1, MiniKit), with pen-down speed and acceleration as percentages, as in the AxiDraw software (defaults 25 and 75). The app warns if the drawing won't fit the model's travel, even turned sideways. These settings don't change the drawing.

## Plot simulation

**Simulate plot** draws the line as the AxiDraw will: pen by pen, in plotting order, at the plotter's speed (sped up ×1 to ×3000 with the slider), with a ring showing the pen (filled when down, hollow when travelling). In CMYK it pauses at each pen change. Beside the button is the estimated plot time (hover over it for each pen).

The timing uses a motion model like a plotter's planner: the pen slows for each curve (junction deviation 0.05 mm), accelerates and brakes at the set rate, and never exceeds the set speed. Top speed and acceleration follow the AxiDraw software's defaults (about 220 mm/s in its default fine-resolution mode, 40 in/s² at 100%). It is an estimate, not a measurement: likely within 20–30%. On the test photo, an A4 plot with a 2 cm border at 25% speed takes about 31 min in mono (88 m of line) and 1 h 14 min in CMYK (209 m, plus three pen changes). The command line prints the same estimate.

### Movie

**Save movie…** (the camera button beside the speed slider, or the ⋯ menu; `--movie file.mp4 --seconds 30` on the command line) saves the simulation as an MP4 to share: 30, 15 or 60 seconds, chosen as the file type. The sheet of paper fills the frame (1080 pixels on its short side, 30 frames a second). It starts slowly enough to follow the pen, marked with a ring, then speeds up over the first quarter; the ring fades once the pen is too fast to follow. It pauses briefly at each pen change and ends on the finished drawing. There is no sound. It uses the H.264 encoder built into Windows.

## Proof booklet

**Proof booklet…** (and `--booklet` on the command line) draws the photo again with each style setting varied in turn, every other setting as it is now. Each setting gets five values: its minimum, halfway down, the current value, halfway up and its maximum (`--steps 3` gives halfway down, current, halfway up). Each drawing comes with a close-up of the eyes, its tone error and its line length; the current drawing is outlined in blue.

- **PDF, for printing:** A4 landscape, a cover page with the photo, the base drawing and every setting, then a page per setting with its help text. About 15 MB.
- **HTML, for the screen:** `name.html` with a `name_files` folder beside it (keep them together). A sidebar jumps between settings; click a drawing to open it full size; each drawing's **settings** file opens with **Load settings…**. About 50 MB.

Up to 22 settings are varied (at most 89 drawings): the Walk, Face and Colour settings, *Tone separation*, *Coverage radius* and, with the matting model, *Background*. The other tone settings are left to *Estimate tone settings*, colour settings appear only in CMYK, *Hair flow* only with the face-parsing model, *Catchlight size* only when catchlights were found. On 16 cores a CMYK booklet of about 60 drawings (before the newest settings were added) took about 80 s at the earlier 0.35 mm defaults; expect several minutes at the fine-line defaults.

## Photo advice

When a photo is opened it is measured, and the rules in `advice/photo-advice.json` suggest settings for it. With an untouched look the advice is applied before the first drawing; settings that were changed or loaded are only offered it. The file is copied beside the app when it is built, and read again for every photo, so a rule can be added without a new build (edit the copy in the app's own `advice` folder to try it at once, and the one in the repository to keep it).

```json
{
  "id": "hard-shadows",
  "when": { "faceDarkest": "<0.32", "lidsTone": "<0.33" },
  "set": { "DarknessGamma": 1.8, "FeatureDetail": 0.1 },
  "why": "Deep shadows on the face: the eyes and nose would fill in solid.",
  "learnedFrom": "Jack"
}
```

All conditions must hold (`<`, `<=`, `>`, `>=`, `0.2..0.4`); `mode` is `cmyk` or `mono`, and `now.Density` tests a current setting. Later rules win. A rule without `set` only gives a hint. Mistakes are shown on the card and that rule is skipped.

To see the numbers for a photo: `LinePortraits.Cli photo.jpg --mode cmyk --survey`. To draw with the advice: `--advice`.

**Photo analysis…** in the ⋯ menu (`--analyse` on the command line) shows the measurements in words, how much lighter or darker than the photo each part of the drawing came out, and suggestions to apply. Those judged from the drawing come from the `drawingRules` list in the same file. They can test `drawnPupils`, `drawnEyelids`, `drawnBrows`, `drawnMouth`, `drawnFace`, `drawnHair`, `drawnNeck` and `drawnBackground` (darker than the photo is +, lighter is −, from −1 to 1; `drawnWhole` when no face was found) and are never applied by themselves. In both lists, a value in quotes with a sign, such as `"-0.04"`, is a step from the current setting.

| Measurement | What it is (tones 0 = black to 1 = white) |
|---|---|
| `faceFound` | 1 if a face was found, else 0 |
| `eyeWidth` | width of an eye, in thousandths of the photo's long side: how large the face is |
| `faceTone` | average tone of the skin on the face |
| `faceDarkest` | tone of the darkest tenth of the face: low = deep shadows |
| `faceLightest` | tone of the lightest tenth of the face: high = glare |
| `faceColour` | strength of colour in the face: near 0 = a black and white photo |
| `faceSides` | difference in tone between the two halves of the face: high = lit from one side |
| `hairTone` | average tone of the hair |
| `hairLightest` | tone of the lightest tenth of the hair |
| `hairColour` | strength of colour in the hair: low = grey, white or black |
| `lidsTone` | average tone just above the eyes |
| `lidsDarkest` | tone of the darkest tenth there: very low = heavy lashes or make-up |
| `mouthColour` | strength of colour in the mouth |
| `backgroundFound` | 1 if the person can be separated from the background, else 0 |
| `backgroundTone` | average tone of the background: near 1 = white or already removed |

## Reproducibility

Every drawing is seeded from the **seed message**: the same photo, settings and message always produce the same drawing, and a different message gives a different one.

**Export SVG…** writes three files side by side:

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
| `--mode mono\|cmyk\|minimal` | Drawing mode |
| `--detail 0..1` | How much a minimal drawing keeps (default 0.3) |
| `--settings file.json` | Settings file saved by the app |
| `--importance face\|edges\|none\|map.png` | Importance source |
| `--strength 0..1` | Legibility dial |
| `--out name` | Output base name |
| `--scale n` | Preview pixels per working pixel |
| `--survey` | Measure the photo, print the numbers and the advice for it, and stop |
| `--analyse` | After drawing, compare it with the photo and print suggestions; writes `<out>_suggested.json` |
| `--advice` | Apply the advice for this photo before drawing |
| `--estimate` | Search tone settings first; prints the report and writes `<out>_estimate.json` |
| `--booklet file.pdf\|file.html` | Write a proof booklet instead of a drawing (`.png` writes the pages as images) |
| `--steps 3\|5` | Values per setting in the booklet (default 5) |
| `--params a,b` | Only these settings, by property name (e.g. `TurnNoise,Momentum`) |
| `--finder auto\|yunet\|haar` | Face finder (default: best installed) |
| `--parsing auto\|resnet34\|resnet18\|off` | Face-parsing model (default: best installed) |
| `--models` | List the face and background models, best first, and whether each is installed |

## Known limitations

- Minimal mode: where hair fades into a white background, a loose piece of outline can be left beside it, and a joining line can still cross a cheek. A small change of *Detail* usually moves such a line.
- The pupils come out lighter than the photo: about 78–80% ink in CMYK and 74–77% in mono, against 90% on the test photo. The eyelids now match it (CMYK, ten seeds: 52% and 70.5% against 51% and 70%; mono: 45% and 68%). Single seeds still vary by several points.
- With default settings the face comes out lighter than the photo: about 52% ink in CMYK and 48.5% in mono, against 56% on the test photo. *Estimate tone settings* fixes most of this.
- Small rings are sometimes traced over and over, mostly in dense areas such as hair. The lap limit reduces them but doesn't remove them.
- The face budget biases where the line goes next but doesn't enforce the share. Each pen's budget is also capped by how much of its darkness is in the face.
- Hair strokes need the face-parsing model; without it, hair is scribbled like everything else. The strand directions are only as good as the photo: on a small photo, or very curly or blurred hair, they come out patchy and the strokes wander. In CMYK the coloured pens still loop underneath the strands, so the effect is clearest in mono.
- In CMYK, strongly coloured darks come out close to black, because the black pen takes over most of the dark tone. On the test photo, dark plum hair is drawn as near-black.
- YuNet finds turned and tilted faces, but the 68-point landmarks are only accurate on faces turned less than about 45°. Profiles fall back to the edge-density map. With only the Haar cascade installed, faces turned more than about 20° or tilted are missed too.
- The preview shows ink as multiplied colour. Real fineliner inks differ, so test them against the screen.
