#!/usr/bin/env bash
# Prints the test filter for one of the four parts of the CLI tests, for the coverage jobs and Windows. The parts take about
# equally long. The fourth is always every test that the others leave out, so a new test runs there.
set -euo pipefail

first='ATestThatNeverEndsIsAResult RelationalAlternativesMatchInManagedFreshAndSwitchedRuns
  ExtraBaselineThreadReachesOnlyTheTestProcesses SeededArtifactsServeOnlyAnEditOfTheSelectedFile
  OnlyTheOriginalBuildSkipsAnalyzers ConditionsAndGettersKeepTheirConversionsInOneBuild
  TestThatNeedsTheOthersNeverRunsFirst RunReportsKillsSurvivorsAndBuildFailuresWithoutChangingInputs
  OtherTestsOfTheClassRunFirstToo TranslatedResourcesUseNoOtherCompilerServer WarmHostRunsTheReusedProjectBuild'
second='StatementsLiteralsAndRemovedBodiesMatchFreshBuilds KillsOfAProcessThatEndedEarlyAreRepeated
  MembersThatACopyWouldChangeAreCompiledOnTheirOwn CompilerRestartsOnlyAfterALargeProjectWithoutOriginalAnalyzers
  MutantsBuiltInMemoryMatchNormalBuilds UnsupportedProjectsKeepTheNormalBuild AKillReportedJustBeforeACrashIsRepeated
  StoppingWhileTestClassesWaitKeepsTheProcess FullSuiteDecidesWhenTheTestsThatRunFirstCannotReachTheMutant
  SkippingOriginalAnalyzersKeepsOutcomes BaselineThatFailsWithAnExtraThreadIsRepeatedWithoutIt'
third='MethodCopiesMatchNormalBuilds SwitchedExecutionMatchesFreshWithInitializationAndIsolatedState
  ATestThatNeedsTheDataOfAnotherClassKillsNoMutant LeakedRuntimeStateStartsOverWithoutTheWarmHost
  OutcomeReuseRequiresCompleteInputsAndAnIntactCache
  AnalyzerErrorOnlyInInstrumentedCodeWithoutOriginalAnalyzersKeepsOutcomes
  ClassNamedAfterTheFileMustPassWithoutAMutantFirst OnlyATestWithoutAKillShowsTheLeakBehindAFalseKill
  ClassNamedAfterTheFileIsOnlyAGuess ProjectsWhereCopiesCouldDifferCompileEveryMutantOnItsOwn
  SwitchedCacheDoesNotReuseFreshEntriesOrPublishFallbacks'

# A renamed test would move to the fourth part without a word.
for name in $first $second $third; do
  grep -rqE --include='*.cs' " $name(<[^>]*>)?\(" "$(dirname "$0")/../tests/Rmut.Cli.Tests" ||
    { echo "$0 lists $name, but no test has that name." >&2; exit 1; }
done

# The lists are split into names on purpose.
# shellcheck disable=SC2086
named() { printf 'FullyQualifiedName~.%s\n' $1 | paste -sd '|'; }
# shellcheck disable=SC2086
without() { printf 'FullyQualifiedName!~.%s\n' $1 | paste -sd '&'; }

# Each part leaves out what an earlier part names, so no test can run twice.
case "${1:-}" in
  first) named "$first" ;;
  second) echo "($(named "$second"))&$(without "$first")" ;;
  third) echo "($(named "$third"))&$(without "$first $second")" ;;
  fourth) without "$first $second $third" ;;
  *) echo 'Usage: cli-coverage-part.sh first|second|third|fourth' >&2; exit 2 ;;
esac
