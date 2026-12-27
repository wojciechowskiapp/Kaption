# Kaption's own OpenCvSharpExtern.dll

Kaption reads the screen with [OpenCV](https://github.com/opencv/opencv) through
[OpenCvSharp](https://github.com/shimat/opencvsharp). Their ready-made library is not signed, and Windows 11's Smart App
Control can block an unsigned file. So Kaption's releases carry a build of our own, signed with the rest of the app.

- Same sources and version as the OpenCvSharp4 packages, unchanged, with the parts Kaption uses: `core`, `imgproc` and
  `imgcodecs`, PNG and JPEG pictures. The file keeps its name because OpenCvSharp loads it by name. Its details (Properties, Details)
  say that Kaption built it.
- `build.ps1` pins both sources by commit and Intel IPP by SHA-256, and stops when a setting that decides a pixel or the
  speed differs from the official package.
- The public repository's **OpenCV build** workflow runs it on a clean GitHub machine: start it by hand, or push the
  branch `build/opencv`. The run keeps the library, its SHA-256, OpenCV's build settings and the licence texts, and GitHub
  attests where the file came from: `gh attestation verify OpenCvSharpExtern.dll --repo wojciechowskiapp/Kaption`.

A normal build of the app needs none of this: it uses the OpenCvSharp4 package's library.

## A new build

For every new OpenCvSharp4 version (a release refuses to start with another one) and every OpenCV security fix:

1. Change both commits in `build.ps1` and the versions in `version.rc`, and run the workflow.
2. Download the run's `opencv-kaption`, check it with the attestation command above, and prove that Kaption reads the same:
   every recorded scene with the old and the new file must show no differing field.
3. Attach `OpenCvSharpExtern.dll` to a release of its own in the public repository, tagged `opencv-<version>` and marked as a pre-release, so
   the newest Kaption stays "Latest".
4. Write its version, SHA-256, address and run into `library.json`, and the licences of its parts into `THIRD_PARTY_LICENSES.txt`.

A release build downloads the file `library.json` names and refuses any other. The signing step does the same.
