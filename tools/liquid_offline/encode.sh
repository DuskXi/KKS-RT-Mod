#!/usr/bin/env bash
# The liquid line's offline runs (design section 69): a run's raw frames (<view>.rgb, <view>_slow.rgb, from the GPU checks'
# scene runner) into videos and frame sheets. MIT.
#   encode.sh <run dir with run.txt and the .rgb files> <out dir> [gif] [keep]
# <view>.mp4: real time, 30 frames a second; <view>_slow.mp4: the first seconds at 240 a second played at 30 (8 x slow);
# <view>_sheet.png: 12 frames over the clip, 4 x 3; with "gif" also <view>.gif at full width; "keep" keeps the .rgb files.
set -euo pipefail
run="$1"
out="$2"
mkdir -p "$out"
line=$(grep '^views ' "$run/run.txt")
read -r _ rest <<<"$line"
words=($rest)
n=${#words[@]}
w=${words[$((n - 2))]}
h=${words[$((n - 1))]}
views=("${words[@]:0:$((n - 2))}")
frame=$((w * h * 3))
for v in "${views[@]}"; do
  for clip in "$v" "${v}_slow"; do
    raw="$run/$clip.rgb"
    [ -s "$raw" ] || continue
    frames=$(($(stat -c %s "$raw") / frame))
    ffmpeg -v error -y -f rawvideo -pix_fmt rgb24 -s "${w}x${h}" -r 30 -i "$raw" -c:v libx264 -preset slow -crf 15 -pix_fmt yuv420p "$out/$clip.mp4"
    every=$(((frames + 11) / 12))
    ffmpeg -v error -y -i "$out/$clip.mp4" -vf "select='not(mod(n\,$every))',scale=$((w / 4)):-1,drawtext=text='%{pts\\:hms}':x=8:y=8:fontsize=20:fontcolor=white:box=1:boxcolor=black@0.5,tile=4x3" -frames:v 1 "$out/${clip}_sheet.png" 2>/dev/null ||
      ffmpeg -v error -y -i "$out/$clip.mp4" -vf "select='not(mod(n\,$every))',scale=$((w / 4)):-1,tile=4x3" -frames:v 1 "$out/${clip}_sheet.png"
    if [ "${3:-}" = gif ]; then
      ffmpeg -v error -y -i "$out/$clip.mp4" -vf "fps=15,split[a][b];[a]palettegen=max_colors=256[p];[b][p]paletteuse=dither=sierra2_4a" "$out/$clip.gif"
    fi
    echo "$clip: $frames frames -> $out/$clip.mp4"
  done
done
cp "$run/run.txt" "$out/run.txt"
if [ "${3:-}" != keep ] && [ "${4:-}" != keep ]; then
  rm -f "$run"/*.rgb
fi
