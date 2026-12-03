#!/usr/bin/env sh
# Downloads the public GloVe 6B word vectors (Stanford NLP, PDDL 1.0) for Faro.AnnCompare and
# extracts the 100-dimensional file. About 822 MB to download; nothing here is committed
# (the target folder is gitignored). Usage:
#
#   sh benchmarks/Faro.AnnCompare/download-glove.sh
#   dotnet run -c Release --project benchmarks/Faro.AnnCompare -- \
#       --data text:benchmarks/Faro.AnnCompare/data/glove.6B.100d.txt --n 100000 --queries 1000
set -eu

target="$(dirname "$0")/data"
mkdir -p "$target"
if [ ! -f "$target/glove.6B.100d.txt" ]; then
    curl -fL --retry 3 -o "$target/glove.6B.zip" https://nlp.stanford.edu/data/glove.6B.zip
    unzip -o "$target/glove.6B.zip" glove.6B.100d.txt -d "$target"
    rm "$target/glove.6B.zip"
fi
echo "ready: $target/glove.6B.100d.txt"
