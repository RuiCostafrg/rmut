"""Diagnostic only. Run inside a disposable, patched SmartEnum checkout's parent."""
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import uuid

root = Path.cwd()
project = root / 'source/src/SmartEnum'


def cases(evidence):
    log = (evidence / 'tool.log').read_text()
    raw = re.findall(r'^Fresh classification ([0-9A-F]{64}):', log, re.M)
    retries = re.findall(r'^Default return retry \[([0-9A-F]{64})\]: Passed', log, re.M)
    edits = {m['id']: m for m in json.loads((evidence / 'rmut.json').read_text())['mutants']}
    selected = [k for k, m in edits.items() if m['path'] == 'src/SmartEnum/ThrowHelper.cs']
    if (len(edits), len(set(raw)), len(set(retries)), len(selected)) != (396, 205, 28, 8):
        raise ValueError('Unexpected SmartEnum route inventory')
    if not set(retries) <= set(raw) or set(raw) & set(selected):
        raise ValueError('Inconsistent retry or selected identities')
    for key in raw + selected:
        edit = edits[key]
        yield {k: edit[k] for k in ('id', 'path', 'offset', 'original', 'replacement')}
        if key in retries:
            replacement = '{ return default; }' if edit['replacement'] == '{}' else 'return default;'
            yield dict(id=key, path=edit['path'], offset=edit['offset'],
                       original=edit['original'], replacement=replacement)


def oracle(edit, compiler, pipe, args):
    source = (root / 'source' / edit['path']).resolve()
    if not source.is_relative_to(project) or source.suffix != '.cs':
        raise ValueError(source)
    data = source.read_bytes()
    text = data.decode('utf-8-sig')
    start = edit['offset']
    end = start + len(edit['original'])
    if text[start:end] != edit['original']:
        raise ValueError(edit['id'])
    changed = text[:start] + edit['replacement'] + text[end:]
    reference = root / 'oracle-ref.dll'
    reference.unlink(missing_ok=True)
    try:
        source.write_bytes(changed.encode('utf-8'))
        result = subprocess.run(['dotnet', 'exec', compiler, '/noconfig', '/shared:' + pipe, *args],
                                cwd=project, capture_output=True, text=True, timeout=90)
    finally:
        source.write_bytes(data)
    errors = sorted(set(re.findall(r'\berror ([A-Z]+[0-9]+):', result.stdout + result.stderr)))
    if result.returncode != int(bool(errors)) or reference.exists() == bool(errors):
        raise RuntimeError(result.stdout + result.stderr)
    return dict(edit, errors=errors,
                digest=None if errors else hashlib.sha256(reference.read_bytes()).hexdigest().upper())


def main():
    edits = list(cases(Path(sys.argv[1])))
    if len(edits) != 241:
        raise ValueError('Expected exactly 241 isolated cases')
    compiler = Path(sys.argv[2]).resolve()
    pipe = 'rmut-oracle-' + uuid.uuid4().hex
    args = [x for x in Path('arguments.rsp').read_text(encoding='utf-8-sig').splitlines()
            if not x.startswith(('/out:', '/refout:'))]
    args.extend([f'/out:{root}/Ardalis.SmartEnum.dll', f'/refout:{root}/oracle-ref.dll'])
    try:
        results = [oracle(edit, compiler, pipe, args) for edit in edits]
    finally:
        subprocess.run(['dotnet', 'exec', compiler.with_name('VBCSCompiler.dll'),
                        '-pipename:' + pipe, '-shutdown'], timeout=60, check=True)
    Path('oracle.json').write_text(json.dumps(results))


if __name__ == '__main__':
    main()
