# Proof of the Rust engine's token and outcome rules

Run from the repository root on Linux with pdd-kit 0.0.14, Cargo, a C compiler and Python 3.10 or later:

```sh
bash verification/prove.sh
```

The `pdd` CI job runs the same script. Nothing here is part of the NuGet package.

## What Verus proves

[extract.py](extract.py) copies code from [the engine](../src/Rmut.Native/src) into [gate.rs.in](gate.rs.in) on every run. Verus then checks it for every possible input.

- **Token separation.** `tokens_merge` returns true exactly when two adjacent characters start a longer C# operator or a comment. The engine adds a space in those cases. Without it, `a-+b` would become `a++b`, and `a!!=b` would become `a!==b`. The mutant would then fail to compile, and rmut would never test it.
- **Verdicts.** A mutant is `Killed` only when its tests failed, and `Survived` only when they passed. A build failure, timeout or runner error is reported as itself.
- **Baseline.** The engine goes on to mutants only when the original tests passed. This also holds when it prepares the build before those tests have finished.

## What the replay tests

[replay.py](replay.py) starts the built engine and plays the .NET host's side of the protocol. It covers each supported operator next to each combination of 6 left and 12 right operand forms. For every edit it checks, with its own C# tokenizer, that exactly one operator token changed. It also checks the mutant's ID, line and replacement, all five test outcomes and every failing baseline, immediate or deferred.

This is a test of the listed cases, not a proof. It covers what the proof leaves out: where the engine calls `tokens_merge`, operator discovery, and the protocol.

Everything that .NET code does with a mutant is outside the proof and only tested. This includes how Rmut builds it, and the option that puts many mutants into one assembly as method copies.

## What is trusted

- The operator table in `gate.rs.in`, copied from the C# standard.
- The text extraction, which stops if the engine's code no longer matches.
- Verus, its solver Z3 and the Rust compiler.

## Known limits of discovery

These are parser limits, outside the proof:

- Two comparisons passed as adjacent arguments, as in `f(a < b, c > d)`, are read as a generic type. The engine misses both operators.
- A `//` comment that ends with U+0085, U+2028 or U+2029 instead of a normal line break hides the code after it.
