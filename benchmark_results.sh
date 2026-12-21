#!/usr/bin/env bash
# Capture per-request http_code, time_total, size_download for GET https://api.loverallying.uk/people?type=driver
URL="https://api.loverallying.uk/people?type=driver"
COUNT=30
OUT=/var/lib/hermes/.hermes/profiles/rallyingislife/workspace/App-API/benchmark_results.csv

> "$OUT"
for i in $(seq 1 $COUNT); do
    # Combine three curl -w specifiers in one call
    line=$(curl -s -o /dev/null -w "%{http_code} %{time_total} %{size_download}\n" "$URL")
    echo "$i|$line" >> "$OUT"
    sleep 1
done