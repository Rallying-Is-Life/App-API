#!/usr/bin/env bash
# Benchmark GET https://api.loverallying.uk/people?type=driver
# Capture total time (including DNS, TLS, server processing) in seconds.
URL="https://api.loverallying.uk/people?type=driver"
COUNT=30

echo "Benchmarking $URL ( $COUNT requests )"
for i in $(seq 1 $COUNT); do
    time_total=$(curl -s -o /dev/null -w "%{time_total}" "$URL")
    echo "$i,$time_total"
    # small delay to avoid hammering
    sleep 1
done