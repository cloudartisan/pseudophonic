# Third-party notices for tools/ci

These notices cover material that the CI helper scripts in this folder are derived
from. Nothing listed here is shipped to end users.

## LABSN/sound-ci-helpers

`Install-VBCable.ps1` is adapted from `windows/setup_sound.ps1` in
<https://github.com/LABSN/sound-ci-helpers> (commit
19599c3a177e6420c061a473b5aa63d1bc73c925), used under the BSD 3-Clause License:

```text
BSD 3-Clause License

Copyright (c) 2019, Laboratory for Auditory Brain Science and Neuroengineering
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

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
```

## dechamps/FlexASIO

`Install-Scream.ps1` follows the sequence of commands used to install Scream in the
continuous-integration workflow of <https://github.com/dechamps/FlexASIO> (MIT License,
Copyright (c) Etienne Dechamps). No FlexASIO code is included.

## Software downloaded at run time on CI runners

These are downloaded from their publishers each time, pinned by SHA-256 in
`Common.ps1`, and are never stored in this repository:

- Scream 4.0, <https://github.com/duncanthrax/scream>, Microsoft Public License (MS-PL).
- VB-CABLE driver pack, <https://www.vb-cable.com>, by VB-Audio Software. VB-CABLE is a
  donationware, all participations are welcome.
