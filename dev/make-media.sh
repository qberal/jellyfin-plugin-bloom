#!/usr/bin/env bash
# Génère de petits médias de test (mire + bip) avec .nfo, affiche et sous-titres.
set -euo pipefail
cd "$(dirname "$0")"
FF=${FFMPEG:-ffmpeg}

video() { # out duration color [size]
  "$FF" -loglevel error -y -f lavfi -i "testsrc2=size=${4:-640x360}:rate=25:duration=$2" -f lavfi -i "sine=frequency=440:duration=$2" \
    -vf "drawbox=color=$3@0.4:t=fill" -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -shortest "$1"
}
poster() { "$FF" -loglevel error -y -f lavfi -i "color=c=$2:size=400x600" -frames:v 1 "$1"; }

movie() { # root title year tmdb color [size]
  local dir="$1/movies/$2 ($3)"; mkdir -p "$dir"
  video "$dir/$2 ($3).mkv" 12 "$5" "${6:-640x360}"
  poster "$dir/poster.jpg" "$5"
  cat > "$dir/$2 ($3).nfo" <<NFO
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<movie><title>$2</title><year>$3</year><plot>Film de test « $2 ».</plot><genre>Test</genre><uniqueid type="tmdb" default="true">$4</uniqueid><tmdbid>$4</tmdbid></movie>
NFO
  printf '1\n00:00:01,000 --> 00:00:04,000\nBonjour depuis %s\n' "$2" > "$dir/$2 ($3).fre.srt"
}

episode() { # root show season ep color [size]
  local dir="$1/shows/$2/Season 0$3"; mkdir -p "$dir"
  video "$dir/$2 S0$3E0$4.mkv" 6 "$5" "${6:-640x360}"
  cat > "$dir/$2 S0$3E0$4.nfo" <<NFO
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<episodedetails><title>Épisode $4</title><season>$3</season><episode>$4</episode><plot>Épisode de test.</plot></episodedetails>
NFO
}

show() { # root show year tvdb color
  mkdir -p "$1/shows/$2"; poster "$1/shows/$2/poster.jpg" "$5"
  cat > "$1/shows/$2/tvshow.nfo" <<NFO
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<tvshow><title>$2</title><year>$3</year><plot>Série de test.</plot><uniqueid type="tvdb" default="true">$4</uniqueid></tvshow>
NFO
}

tracks() { # file [audio-first] : ajoute au fichier une piste audio française et deux pistes de sous-titres
  local tmp="${1%.mkv}.tmp.mkv" srt; srt=$(mktemp -d)
  printf '1\n00:00:01,000 --> 00:00:03,000\nForcé\n' > "$srt/forced.srt"
  printf '1\n00:00:01,000 --> 00:00:03,000\n[music] Hello\n' > "$srt/sdh.srt"
  local order=(-map 0:v -map 0:a -map 1:a)
  if [ "${2:-}" = audio-first ]; then order=(-map 0:a -map 0:v -map 1:a); fi
  "$FF" -loglevel error -y -i "$1" -f lavfi -i "sine=frequency=880:duration=6" -i "$srt/forced.srt" -i "$srt/sdh.srt" \
    "${order[@]}" -map 2 -map 3 -c:v copy -c:a:0 copy -c:a:1 ac3 -ac:a:1 6 -c:s srt \
    -metadata:s:a:0 language=eng -metadata:s:a:0 title="Original" -metadata:s:a:1 language=fre -metadata:s:a:1 title="VF <5.1> & co" \
    -metadata:s:s:0 language=fre -metadata:s:s:1 language=eng -metadata:s:s:1 title="English SDH" \
    -disposition:a:0 default -disposition:a:1 0 -disposition:s:0 forced -disposition:s:1 hearing_impaired "$tmp"
  mv "$tmp" "$1"; rm -r "$srt"
}

rm -rf data/alice/media data/bob/media
# Alice : trois films et une série de 3 épisodes.
movie data/alice/media "Le Grand Test" 2020 900001 red
tracks "data/alice/media/movies/Le Grand Test (2020)/Le Grand Test (2020).mkv"
movie data/alice/media "Film en Commun" 2019 900003 green
movie data/alice/media "Deux Versions" 2017 900004 orange 1280x720
show data/alice/media "Série de Test" 2021 800001 purple
episode data/alice/media "Série de Test" 1 1 purple
episode data/alice/media "Série de Test" 1 2 purple
tracks "data/alice/media/shows/Série de Test/Season 01/Série de Test S01E02.mkv" audio-first
episode data/alice/media "Série de Test" 1 3 purple 1280x720
episode data/alice/media "Série de Test" 2 1 purple
# Bob : son propre film, exactement le même fichier « Film en Commun » (jamais importé : on garde le sien),
# « Deux Versions » en plus petite qualité (celle d'Alice devient une version de la sienne), et dans la série :
# exactement le même S01E01 qu'Alice, et un S01E03 en plus petite qualité.
movie data/bob/media "Le Film de Bob" 2018 900002 blue
mkdir -p data/bob/media/movies && cp -R "data/alice/media/movies/Film en Commun (2019)" data/bob/media/movies/
movie data/bob/media "Deux Versions" 2017 900004 orange 640x360
show data/bob/media "Série de Test" 2021 800001 purple
mkdir -p "data/bob/media/shows/Série de Test/Season 01"
cp "data/alice/media/shows/Série de Test/Season 01/Série de Test S01E01".* "data/bob/media/shows/Série de Test/Season 01/"
episode data/bob/media "Série de Test" 1 3 purple 640x360
# Comme dans de vraies bibliothèques (REAL=1 ./dev/e2e.sh), pris chez de vrais amis : ce que le Jellyfin d'Alice n'a
# pas su identifier garde le nom de ses fichiers, et une même série est rangée dans deux dossiers (une saison chacun).
real=data/alice/media/real
zorglons="$real/shows/Les Zorglons COMPLETE Season 1"
mkdir -p "$zorglons"
video "$zorglons/Les.Zorglons.S01E01.Le.Depart.1080p.WEB-DL.mkv" 6 teal
video "$zorglons/Les.Zorglons.S01E02.WEBDL.mkv" 6 teal
show "$real" "Plinkovar Saga" 2020 800002 olive
episode "$real" "Plinkovar Saga" 1 1 olive
mkdir -p "$real/shows/Plinkovar Saga (2020)"
poster "$real/shows/Plinkovar Saga (2020)/poster.jpg" olive
cat > "$real/shows/Plinkovar Saga (2020)/tvshow.nfo" <<NFO
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<tvshow><title>Plinkovar Saga</title><year>2020</year><plot>Série de test.</plot><uniqueid type="tvdb" default="true">800002</uniqueid></tvshow>
NFO
episode "$real" "Plinkovar Saga (2020)" 2 1 olive
plinkofilm="$real/movies/Le Plinkofilm (2019) [1080p]"
mkdir -p "$plinkofilm"
video "$plinkofilm/Le Plinkofilm (2019) [1080p].mkv" 8 maroon
cat > "$plinkofilm/Le Plinkofilm (2019) [1080p].nfo" <<NFO
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<movie><title>Le Plinkofilm (2019) (2019) [1080p]</title><year>2019</year></movie>
NFO
touch data/.media-v5
echo "médias générés"
