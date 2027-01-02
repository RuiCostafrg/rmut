#!/usr/bin/env bash
# Prints the Homebrew formula for a release package. The tap takes it from the GitHub release.
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 PACKAGE VERSION" >&2
  exit 2
fi

sha256=$(python3 -c 'import hashlib, sys; print(hashlib.sha256(open(sys.argv[1], "rb").read()).hexdigest())' "$1")
cat <<EOF_FORMULA
class Rmut < Formula
  desc "Mutation testing for C# projects"
  homepage "https://github.com/RuiCostafrg/rmut"
  url "https://github.com/RuiCostafrg/rmut/releases/download/v$2/Rmut.$2.nupkg"
  version "$2"
  sha256 "$sha256"
  license "MIT"

  depends_on "dotnet@10" => :test
  uses_from_macos "unzip" => :build

  def install
    # Homebrew takes a NuGet package for an Office document and does not unpack it.
    system "unzip", "-q", "Rmut.#{version}.nupkg", "tools/*"
    libexec.install Dir["tools/net10.0/any/*"]
    (bin/"rmut").write <<~SH
      #!/bin/sh
      if ! command -v dotnet >/dev/null; then
        echo "Rmut needs the .NET 10 or 11 SDK, and dotnet is not on the PATH." >&2
        exit 1
      fi
      exec dotnet "#{libexec}/Rmut.Cli.dll" "\$@"
    SH
  end

  def caveats
    <<~TEXT
      Rmut uses the dotnet on your PATH and needs the .NET 10 or 11 SDK.
    TEXT
  end

  test do
    ENV.prepend_path "PATH", Formula["dotnet@10"].opt_bin
    assert_match "Usage: rmut run", shell_output("#{bin}/rmut --help")
  end
end
EOF_FORMULA
