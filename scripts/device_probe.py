import re, subprocess

adb = r'C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools\adb.exe'
serial = 'RF8NA0LLRJW'

def run(args, timeout=12):
    r = subprocess.run([adb, '-s', serial] + args, capture_output=True, text=True, timeout=timeout, errors='replace')
    return r.returncode, r.stdout, r.stderr

print('--- 1. Selected non-PII getprop keys (Phase 1.5 telemetry validation) ---')
keys = [
    'ro.product.model', 'ro.product.manufacturer', 'ro.product.brand', 'ro.product.device',
    'ro.build.version.release', 'ro.build.version.sdk', 'ro.build.version.security_patch',
    'ro.boot.flash.locked', 'ro.boot.verifiedbootstate', 'ro.oem_unlock_supported',
    'ro.boot.slot_suffix', 'gsm.version.baseband', 'ro.product.cpu.abi', 'ro.hardware'
]
for k in keys:
    rc, out, err = run(['shell', 'getprop', k])
    print(f'  {k} = {out.strip()!r} (rc={rc})')

print('\n--- 2. Kernel, Uptime, Battery & Storage df -k checks ---')
for cmd in (
    ['shell', 'uname', '-r'],
    ['shell', 'cat', '/proc/uptime'],
    ['shell', 'df', '-k', '/data'],
    ['shell', 'df', '-k', '/storage/emulated'],
    ['shell', 'df', '-k', '/storage/emulated/0'],
    ['shell', 'df', '-k', '/sdcard'],
):
    rc, out, err = run(cmd)
    label = ' '.join(cmd)
    print(f'  {label} -> rc={rc} | out={out.strip()[:200]!r} | err={err.strip()[:120]!r}')

print('\n--- 3. File Manager Read-Only Proof (ls -la & scoped storage check) ---')
for p in ('/sdcard', '/storage/emulated/0/Android/data', '/data/data'):
    rc, out, err = run(['shell', 'ls', '-la', p])
    lines = [l for l in out.splitlines() if l.strip()]
    # Only show directory/mode shapes (first 4 non-personal lines or count)
    sample = [l[:70] for l in lines[:3]]
    print(f'  ls -la {p} -> rc={rc} | lines={len(lines)} | first3={sample} | err={err.strip()[:120]!r}')

print('\n--- 4. App Manager Read-Only Proof (pm list packages -e/-d -f -U -i) ---')
PM_RE = re.compile(r'^package:(?P<body>\S+)(?:\s+uid:(?P<uid>\d+))?(?:\s+installer=(?P<inst>\S+))?$')
for flag in ('-e', '-d'):
    rc, out, err = run(['shell', 'pm', 'list', 'packages', flag, '-f', '-U', '-i'])
    lines = [l for l in out.splitlines() if l.strip()]
    parsed_ok = sum(1 for l in lines if PM_RE.match(l))
    eq_multi = sum(1 for l in lines if l.count('=') > 2)
    sample_sys = [l for l in lines if '/system/' in l or '/product/' in l][:2]
    print(f'  pm list packages {flag} -f -U -i -> rc={rc} | total={len(lines)} | parsed_ok={parsed_ok} | multi_equals={eq_multi}')
    for s in sample_sys:
        print(f'    sample: {s}')

print('\n--- 5. Logcat Read-Only Proof (logcat -d -t 5 -v threadtime) ---')
LOG_RE = re.compile(r'^(\d{2}-\d{2})\s+(\d{2}:\d{2}:\d{2}\.\d{3})\s+(\d+)\s+(\d+)\s+([VDIWEF])\s+(.+?):\s?(.*)$')
rc, out, err = run(['logcat', '-d', '-t', '5', '-v', 'threadtime'])
lines = [l for l in out.splitlines() if l.strip() and not l.startswith('---------')]
matched = sum(1 for l in lines if LOG_RE.match(l))
print(f'  logcat -d -t 5 -v threadtime -> rc={rc} | lines={len(lines)} | regex_matched={matched}')
