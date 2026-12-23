"""Diagnostic: make this build of Rmut write its instrumented source to $RMUT_DIAG_DUMP."""
p = "src/Rmut.Cli/EvaluationSession.cs"; s = open(p).read()
a = "        if (replaySnapshot is { } snapshot && replayCompilerSdk"
assert s.count(a) == 1
open(p, "w").write(s.replace(a, """        if (Environment.GetEnvironmentVariable("RMUT_DIAG_DUMP") is { } dump)
            foreach (var file in files)
            {
                var target = Path.Combine(dump, Path.GetRelativePath(root, originals[file.Index]));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, file.Content, cancellation);
            }
""" + a))
