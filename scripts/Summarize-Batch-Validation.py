#!/usr/bin/env python3
"""Verify stage-5 evidence and summarize matching trees without retaining file bodies."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def fingerprint(entries):
    fields = []
    for item in sorted(entries, key=lambda row: row['path']):
        path = base64.b64encode(item['path'].encode('utf-8')).decode('ascii')
        size = '?' if item['size'] is None else str(item['size'])
        digest = item['hash'] or '?'
        fields.append(f"{path}\t{item['kind']}\t{size}\t{digest}\n")
    return hashlib.sha256(''.join(fields).encode('utf-8')).hexdigest()


def summarize(root):
    catalog = json.loads((root / 'datasets.json').read_text(encoding='utf-8-sig'))
    expected = {item['name']: item for item in catalog}
    windows = json.loads((root / 'windows.json').read_text(encoding='utf-8-sig'))
    android = json.loads((root / 'android.json').read_text(encoding='utf-8-sig'))
    results = windows + android
    required = {(direction, dataset, concurrency) for direction in ['Windows-Windows', 'Windows-Android', 'Android-Windows'] for dataset in expected for concurrency in [1, 2]}
    assert len(results) == 24 and {(x['direction'], x['dataset'], x['concurrency']) for x in results} == required
    for result in results:
        entries = json.loads((root / result['tree']).read_text(encoding='utf-8-sig'))
        dataset = expected[result['dataset']]
        assert fingerprint(entries) == fingerprint(dataset['entries']), result
        assert result['state'] == 'saved' and result['bytes'] == dataset['bytes'] and result['entries'] == len(entries)
        if result['bytes'] > 1 << 30:
            assert result['heapPeak'] - result['heapBefore'] < 256 * 1024 * 1024
        if result['bytes'] > 32 * 1024 * 1024:
            assert result['clipboardExchanges'] > 0
        result['treeSha256'] = fingerprint(entries)
    suite = ET.parse(root / 'interop-test.xml').getroot()
    assert suite.get('tests') == '1' and suite.get('skipped') == '0' and suite.get('failures') == '0'
    report = {
        'environment': json.loads((root / 'environment.json').read_text(encoding='utf-8-sig')),
        'datasets': [dict(name=x['name'], files=sum(y['kind'] == 'file' for y in x['entries']), directories=sum(y['kind'] == 'directory' for y in x['entries']), bytes=x['bytes'], treeSha256=fingerprint(x['entries'])) for x in catalog],
        'cases': results,
        'allTreesVerified': True,
        'realDeviceAndUiAcceptance': 'skipped at user request',
    }
    (root / 'summary.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print('| Direction | Dataset | Files in parallel | Seconds | MiB/s | Heap peak MiB | Heap growth MiB | Clipboard exchanges |')
    print('| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |')
    for x in results:
        print(f"| {x['direction']} | {x['dataset']} | {x['concurrency']} | {x['elapsedMs']/1000:.2f} | {x['throughputMiBs']:.3f} | {x['heapPeak']/1048576:.1f} | {(x['heapPeak']-x['heapBefore'])/1048576:.1f} | {x['clipboardExchanges']} |")


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('directory', type=Path)
    summarize(parser.parse_args().directory.resolve())
