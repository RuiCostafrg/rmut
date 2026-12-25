#!/usr/bin/env bash
# Prints the test filter for one half of the CLI tests. The tests build real projects one at a time, so two jobs share
# them. The halves take about equally long, and the second half is always every test that the first one leaves out.
set -euo pipefail

first=
for name in StatementsLiterals SwitchedExecution RelationalAlternatives ExtraBaselineThread OutcomeReuse \
    ConditionsAndGetters SeededArtifacts KillsOfAProcess MutantsBuiltInMemory UnsupportedProjects ATestThatNeverEnds; do
  first+="${first:+|}FullyQualifiedName~$name"
done

case "${1:-}" in
  first) echo "$first" ;;
  second) sed 's/~/!~/g; s/|/\&/g' <<< "$first" ;;
  *) echo 'Usage: cli-test-half.sh first|second' >&2; exit 2 ;;
esac
