# Third-party notices

## Flow Launcher Windows Search provider

`src/FlashSearch.Core/Services/WindowsSearchIndexProvider.cs` adapts query construction,
special-character handling, Windows Search catalog access, and file URL decoding from
Flow Launcher’s Explorer plugin Windows Search provider.

Copyright (c) 2019 Flow-Launcher; Copyright (c) 2015 Wox.

The MIT License (MIT)

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## System.Data.OleDb

The `System.Data.OleDb` package is distributed by Microsoft under the MIT
License. Its package license and third-party notices are provided by NuGet.

## SharpZipLib

FlashSearch uses SharpZipLib 1.4.2 for streaming ZIP creation and WinZip AES-256
encryption. Copyright © 2000-2022 SharpZipLib Contributors. The package is
distributed under the MIT License; see the package metadata and project site at
https://github.com/icsharpcode/SharpZipLib.

## Google APIs Client Library for .NET

FlashSearch uses Google.Apis.Drive.v3 1.78.0.4327 and its Google.Apis / Google.Apis.Auth
dependencies for OAuth authorization and Google Drive REST uploads. These packages
are distributed under Apache-2.0; package notices and source are available from
https://github.com/googleapis/google-api-dotnet-client.

## Extism .NET SDK and Windows runtime

FlashSearch uses Extism.Sdk 1.10.0 and Extism.runtime.win-x64 1.13.0 to execute
third-party WebAssembly plugins with memory, fuel, and call-time limits.
Copyright 2022 Dylibso, Inc.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## SharpCompress

FlashSearch uses SharpCompress 1.0.0 for extracting `.zip`, `.7z`, `.rar`, `.tar`, `.gz`, and `.xz`
archives in `UnarchiveBentoPlugin`. Distributed under the MIT License.

## SymSpell

`src/FlashSearch.Core/Services/PrefixFstIndex.cs` adapts the Symmetric Delete spelling correction
algorithm from SymSpell (Copyright © 2025 Wolf Garbe, MIT License).

## USearch

`src/FlashSearch.Core/Services/SemanticVectorIndex.cs` uses Cloud.Unum.USearch 2.26.6 for
optional HNSW vector indexing. Distributed under the Apache-2.0 License.

## MftReader

`src/FlashSearch.Core/Services/NtfsMftIndexProvider.cs` adapts the NTFS USN/MFT
record enumeration model from Scicrop's MftReader. The port is read-only and
does not create or resize USN journals. The source project is Apache-2.0; its
license is included in `THIRD-PARTY-NOTICES-MftReader.txt`.

## Files Community shell context-menu safeguards

`src/FlashSearch.App/ShellComCallTimeout.cs` adapts the COM call-cancellation
mechanism used by Files Community's `ComCallTimeout`, and
`NativeShellContextMenu.cs` uses its bounded shell-command handling pattern.
Copyright (c) 2018-present Files Community.

The MIT License (MIT)

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

The `System.Data.OleDb` and `tlbimp-Microsoft.Search.Interop` package dependencies retain
their own licenses and notices as distributed by NuGet.
