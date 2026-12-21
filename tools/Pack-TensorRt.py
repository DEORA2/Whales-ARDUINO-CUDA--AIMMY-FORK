"""Packs the TensorRT runtime DLLs Whales' automatic TensorRT setup downloads, one zip per DLL, plus manifest.json.

Usage:
    python tools/Pack-TensorRt.py <NVIDIA's unzipped TensorRT bin folder> <output folder> <version, e.g. 10.16.1.11> <release tag>

The release tag names the TensorRT build, e.g. tensorrt-10.16.1.11-cuda13 for NVIDIA's ...cuda-13.2 zip (the CUDA build of
Whales needs TensorRT built for the same CUDA major as its ONNX Runtime). Upload every <dll>.zip unchanged to a new GitHub
pre-release with that tag (a pre-release, so the updater and the release lists skip it), never over an existing tag's
files, then copy the tag, sizes and SHA-256s from manifest.json into Aimmy2/Other/TensorRtPackage.cs. Make-Release.ps1
refuses to build the CUDA release until the pinned files are on GitHub. Only the runtime .dll files go up: NVIDIA's licence
lets an application distribute those, and nothing else in the SDK.
"""
import hashlib, json, os, sys, time, zipfile

if len(sys.argv) != 5:
    sys.exit(__doc__)
src, out, version, tag = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
NEED = ['nvinfer_10.dll', 'nvinfer_plugin_10.dll', 'nvonnxparser_10.dll'] + \
       [f'nvinfer_builder_resource_{a}_10.dll' for a in ('sm75', 'sm80', 'sm86', 'sm89', 'sm90', 'sm100', 'sm120', 'ptx')]
os.makedirs(out, exist_ok=True)
manifest = {'tensorrt': version, 'tag': tag, 'files': []}
for name in NEED:
    path = os.path.join(src, name)
    st = os.stat(path)
    dll_sha = hashlib.sha256()
    zpath = os.path.join(out, name + '.zip')
    with open(path, 'rb') as fin, zipfile.ZipFile(zpath, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as zout:
        entry = zipfile.ZipInfo(name, date_time=time.localtime(st.st_mtime)[:6])
        entry.compress_type = zipfile.ZIP_DEFLATED
        with zout.open(entry, 'w', force_zip64=True) as fout:
            for block in iter(lambda: fin.read(1 << 20), b''):
                dll_sha.update(block)
                fout.write(block)
    with open(zpath, 'rb') as f:
        zip_sha = hashlib.sha256(f.read()).hexdigest()
    manifest['files'].append({'dll': name, 'dllSize': st.st_size, 'dllSha256': dll_sha.hexdigest(),
                              'asset': name + '.zip', 'assetSize': os.path.getsize(zpath), 'assetSha256': zip_sha})
    print(f"{name:42s} {st.st_size / 1e6:7.1f} MB -> {os.path.getsize(zpath) / 1e6:7.1f} MB", flush=True)
with open(os.path.join(out, 'manifest.json'), 'w') as f:
    json.dump(manifest, f, indent=2)
print(f"Then: gh release create {tag} --prerelease --title \"TensorRT {version} runtime for Whales\" --notes-file <notes.md> " +
      " ".join(f"{os.path.join(out, x['asset'])}" for x in manifest['files']))
