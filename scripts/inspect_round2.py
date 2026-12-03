import os

def show_files(title, base, files, max_lines=50):
    print('=' * 90)
    print(f'SECTION: {title}')
    for f in files:
        p = os.path.join(base, f)
        if not os.path.isfile(p):
            print(f'\n--- {f} [MISSING] ---')
            continue
        lines = open(p, encoding='utf-8', errors='replace').read().splitlines()
        print(f'\n--- {f} ({len(lines)} lines) ---')
        print('\n'.join(lines[:max_lines]))

show_files('ADB-Explorer Services', r'D:\ADB_V2\ADB-Explorer\ADB Explorer\Services', [
    r'ADB\ADBService.cs',
    r'ADB\AdbService.Sync.cs',
    r'ADB\DirectoryLister.cs',
    r'ADB\WiFiPairingService.cs',
    r'FileOperation\FileOperationQueue.cs',
    r'FileOperation\TransferLanes.cs',
    r'FileOperation\PackageInstallOperation.cs',
    r'App\ProcessHandling.cs',
    r'ApkIcon\AxmlManifestReader.cs',
], max_lines=45)

show_files('Droidsmith Core', r'D:\ADB_V2\Droidsmith', [
    r'src\routes\Fastboot.tsx',
    r'src-tauri\src\adb\packages.rs',
    r'src-tauri\src\install.rs',
    r'src-tauri\src\adb\wireless.rs',
    r'src-tauri\src\scrcpy.rs',
    r'src-tauri\src\fleet.rs',
    r'src-tauri\src\diagnostics.rs',
    r'src-tauri\src\backup.rs',
], max_lines=45)

show_files('QADB Core', r'D:\ADB_V2\QADB\composeApp\src\desktopMain', [
    r'kotlin\com\ludoven\adbtool\util\AdbTool.kt',
    r'kotlin\com\ludoven\adbtool\util\ChildProcessRegistry.kt',
    r'kotlin\com\ludoven\adbtool\viewmodel\FileBrowserViewModel.kt',
    r'kotlin\com\ludoven\adbtool\viewmodel\AppViewModel.kt',
    r'kotlin\com\ludoven\adbtool\viewmodel\LogViewModel.kt',
    r'kotlin\com\ludoven\adbtool\viewmodel\DeviceMirrorViewModel.kt',
    r'appResources\common\licenses\scrcpy-NOTICE.txt',
], max_lines=45)

show_files('DroidLink Core', r'D:\ADB_V2\DroidLink', [
    r'src-tauri\src\adb\mod.rs',
    r'src-tauri\src\db\mod.rs',
    r'src-tauri\src\sync\mod.rs',
    r'src-tauri\src\filemanager\mod.rs',
    r'android\app\src\main\java\com\droidlink\companion\data\DataExportReceiver.kt',
], max_lines=45)

print('=' * 90)
print('SECTION: adb-manager ADB & subprocess patterns')
for f in [r'adb_manager\file_manager.py', r'adb_manager\apk_manager.py', r'adb_manager\network_manager.py']:
    p = os.path.join(r'D:\ADB_V2\adb-manager', f)
    lines = open(p, encoding='utf-8', errors='replace').read().splitlines()
    print(f'\n--- {f} ({len(lines)} lines) ---')
    for idx, ln in enumerate(lines, 1):
        if any(k in ln for k in ('def ', 'adb ', 'shell=True', 'subprocess', 'execute_command')):
            print(f'  L{idx}: {ln.strip()[:120]}')
