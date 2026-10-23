# Brief 14 proof: docs/operations/blind-run.md, commands as written, on the 10-file fixture (tuning 3, local run, limit 3).
set -euo pipefail
# Run from the repository root: bash docs/evaluation/results/2026-10-23-blind-run-proof/prove.sh
# Needs eval-runs/corpus-v3 (lossrun eval generate --out eval-runs/corpus-v3 --seed 8) for the fixture's truth, and az login (local run).
SP="$PWD/docs/evaluation/results/2026-10-23-blind-run-proof"

echo "== 0. build"
MSBUILDDISABLENODEREUSE=1 dotnet build src/LossRun.Tool -c Release -o tools/lossrun -nodeReuse:false -v q | grep -E "error|Elapsed"
export LR="$PWD/tools/lossrun/lossrun"
export ARCHIVE="$PWD/src/TestShared/fixtures/import"
export WORK="eval-runs/blind-run-proof"  # relative: Windows Python cannot open /c/... paths
export SEED=14
rm -rf "$WORK"; mkdir -p "$WORK"
cp src/TestShared/fixtures/import-carriers.csv "$WORK/carriers.csv"
python "$SP/make_truth.py" "$WORK/truth.csv"

echo "== 1. import"
"$LR" eval import --in "$ARCHIVE" --out "$WORK/corpus" --carriers "$WORK/carriers.csv"
echo "== 2. truth request (to the data team)"
cat "$WORK/corpus/truth-request.csv"
echo "== 3. seal"
"$LR" eval seal --corpus "$WORK/corpus" --out "$WORK/seal" --tuning 3 --seed "$SEED"
echo "== 6.1 verify"
"$LR" eval verify --corpus "$WORK/corpus" --seal "$WORK/seal/seal-manifest.json"
echo "== 6.2 run (local, limit 3, blind only)"
"$LR" eval run --corpus "$WORK/corpus" --out "$WORK/results/build" --mode local --limit 3 --only-blind "$WORK/seal/seal-manifest.json"
echo "== 7. align"
"$LR" eval align --archive "$WORK/truth.csv" --results "$WORK/results/build" --out "$WORK/align/build" --corpus "$WORK/corpus"
echo "== 8. adjudicate adjudication.xlsx (scripted from the generator's ground truth) + truth"
python "$SP/adjudicate.py" "$WORK"
"$LR" eval truth --archive "$WORK/truth.csv" --aligned "$WORK/align/build/aligned.csv" --adjudication "$WORK/align/build/adjudication.xlsx" --corpus "$WORK/corpus"
echo "== 9. score"
"$LR" eval score --corpus "$WORK/corpus" --results "$WORK/results/build" --out "$WORK/report/build"
echo "== seal-break check"
cp "$WORK/corpus/manifest.json" "$WORK/manifest.bak"
python -c "import json;m=json.load(open('$WORK/corpus/manifest.json'));m['docsRoot']='swapped';json.dump(m,open('$WORK/corpus/manifest.json','w'))"
if "$LR" eval verify --corpus "$WORK/corpus" --seal "$WORK/seal/seal-manifest.json"; then echo "VERIFY SHOULD HAVE FAILED"; exit 1; else echo "verify refused a moved blind set (exit $?)"; fi
cp "$WORK/manifest.bak" "$WORK/corpus/manifest.json"
echo "== done"
