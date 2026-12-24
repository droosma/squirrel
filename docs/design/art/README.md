# Art sources

The Blender sources of the pictures in `web/art/<number>/`.

| File | What it makes |
|---|---|
| `Dockerfile` | An image with Blender and Pillow |
| `sq_final.py` | The frames of the squirrel: `holding`, `burying`, `stashed`, `stuck` |
| `sq_scene.py` | The forest scenes: `hero_day`, `hero_night`, `pan_day`, `pan_night` |
| `pack.py` | The WebP files from the frames and the scenes |

`dapple.webp`, `paper.webp` and `wood.webp` have no source here: these scripts do not make them. Copy them from the current folder.

## Make the art again

Run these commands in an empty work folder that holds a copy of these four files. `pack.py` writes to `page/art/` in that folder.
The last number of a render command is the Cycles sample count. The count of the shipped pictures was not recorded; 64 is an example.
A render uses 14 threads, or the number in the environment variable `THREADS`.

```sh
mkdir -p page/art
docker build -t squirrel-art .
run() { docker run --rm -u "$(id -u):$(id -g)" -v "$PWD":/w squirrel-art "$@"; }

# Squirrel frames: state, number of frames, output folder, width, height, samples
for s in holding:40 burying:24 stashed:44 stuck:36; do
  run blender -b --python /w/sq_final.py -- "${s%:*}" "${s#*:}" /w/frames 448 345 64
done

# Scenes: one picture each
for n in day night; do
  run blender -b --python /w/sq_scene.py -- hero_$n single:0 /w/scenes/tall 960 1200 64
  run blender -b --python /w/sq_scene.py -- hero_$n single:0 /w/scenes/wide 1440 900 64
  run blender -b --python /w/sq_scene.py -- pan_$n single:0 /w/scenes/pan 1500 540 64
done

run python3 /w/pack.py /w/frames /w/scenes
```

## Put a new picture in the app

A browser keeps the art for good and never looks for a newer file. A changed picture needs a new folder number:

1. Copy all files of the current `web/art/<number>/` to `web/art/<number + 1>/`, then copy the new files over them.
2. Set `ART_NUMBER` in `web/lib/art-cache.js` to the new number.
3. Change the old number in all other paths (`git grep -n "art/<number>"`: style sheets, tests and `extension/tools/copy-shared.mjs`), then delete the old folder.
4. Run `node extension/tools/copy-shared.mjs`, then `npm test --prefix web` and `npm test --prefix extension`.
