# 서드파티 고지 (Third-Party Notices)

이 저장소는 MIT 라이선스(`LICENSE`)로 배포됩니다. 아래 서드파티 코드를 포함하거나 옮겨 쓰므로 해당 라이선스 고지를 여기에 둡니다.

## CPython math.fsum (PSF License Version 2)

- 출처: https://github.com/python/cpython/blob/main/Modules/mathmodule.c
- 저작권: Copyright (c) 2001-2026 Python Software Foundation; All Rights Reserved
- 사용 위치: `csharp/src/AsterCache.Core/Plan/Orbit/OrbitPlanner.cs` 의 `FSum`. CPython `math.fsum`의 정확 합산 알고리즘을 같은 구조로 옮긴 것입니다.
- 알고리즘 출처: J. R. Shewchuk, "Adaptive Precision Floating-Point Arithmetic and Fast Robust Geometric Predicates" (1997)
- 라이선스 원문: 아래는 CPython 3.11 배포본의 `LICENSE.txt`에 있는 "PYTHON SOFTWARE FOUNDATION LICENSE VERSION 2" 절을 영문 그대로 옮긴 것입니다.

```text
PYTHON SOFTWARE FOUNDATION LICENSE VERSION 2
--------------------------------------------

1. This LICENSE AGREEMENT is between the Python Software Foundation
("PSF"), and the Individual or Organization ("Licensee") accessing and
otherwise using this software ("Python") in source or binary form and
its associated documentation.

2. Subject to the terms and conditions of this License Agreement, PSF hereby
grants Licensee a nonexclusive, royalty-free, world-wide license to reproduce,
analyze, test, perform and/or display publicly, prepare derivative works,
distribute, and otherwise use Python alone or in any derivative version,
provided, however, that PSF's License Agreement and PSF's notice of copyright,
i.e., "Copyright (c) 2001, 2002, 2003, 2004, 2005, 2006, 2007, 2008, 2009, 2010,
2011, 2012, 2013, 2014, 2015, 2016, 2017, 2018, 2019, 2020, 2021, 2022, 2023 Python Software Foundation;
All Rights Reserved" are retained in Python alone or in any derivative version
prepared by Licensee.

3. In the event Licensee prepares a derivative work that is based on
or incorporates Python or any part thereof, and wants to make
the derivative work available to others as provided herein, then
Licensee hereby agrees to include in any such work a brief summary of
the changes made to Python.

4. PSF is making Python available to Licensee on an "AS IS"
basis.  PSF MAKES NO REPRESENTATIONS OR WARRANTIES, EXPRESS OR
IMPLIED.  BY WAY OF EXAMPLE, BUT NOT LIMITATION, PSF MAKES NO AND
DISCLAIMS ANY REPRESENTATION OR WARRANTY OF MERCHANTABILITY OR FITNESS
FOR ANY PARTICULAR PURPOSE OR THAT THE USE OF PYTHON WILL NOT
INFRINGE ANY THIRD PARTY RIGHTS.

5. PSF SHALL NOT BE LIABLE TO LICENSEE OR ANY OTHER USERS OF PYTHON
FOR ANY INCIDENTAL, SPECIAL, OR CONSEQUENTIAL DAMAGES OR LOSS AS
A RESULT OF MODIFYING, DISTRIBUTING, OR OTHERWISE USING PYTHON,
OR ANY DERIVATIVE THEREOF, EVEN IF ADVISED OF THE POSSIBILITY THEREOF.

6. This License Agreement will automatically terminate upon a material
breach of its terms and conditions.

7. Nothing in this License Agreement shall be deemed to create any
relationship of agency, partnership, or joint venture between PSF and
Licensee.  This License Agreement does not grant permission to use PSF
trademarks or trade name in a trademark sense to endorse or promote
products or services of Licensee, or any third party.

8. By copying, installing or otherwise using Python, Licensee
agrees to be bound by the terms and conditions of this License
Agreement.
```

## Rust 상주 서비스의 의존 크레이트 (MIT)

- 사용 위치: `rust/resident` (`AsterCache.Resident.exe`). 버전은 `rust/Cargo.lock` 에 고정되어 있습니다.
- 표기는 `Cargo.lock` 에 고정된 판의 매니페스트(`Cargo.toml` 의 `license`)를 따릅니다. `zmij` 는 "MIT" 하나만 선언하고, `memchr` 는 "Unlicense 또는 MIT", 나머지는 "MIT 또는 Apache-2.0" 이중 라이선스입니다. 이중 라이선스는 그 가운데 MIT 를 택해 아래 허락 고지를 둡니다.
- 실행 파일에 들어가는 크레이트: `serde` 1.0.229, `serde_core` 1.0.229, `serde_json` 1.0.154, `itoa` 1.0.19, `memchr` 2.8.3, `zmij` 1.0.23(MIT), `windows-sys` 0.59.0, `windows-targets` 0.52.6, `windows_x86_64_msvc` 0.52.6
- 이 파일은 릴리스 작업 흐름이 `artifacts/gui` 에 복사하므로 zip 과 설치 프로그램에 함께 들어갑니다.
- 빌드할 때만 쓰고 실행 파일에는 들어가지 않는 크레이트: `serde_derive` 1.0.229, `syn` 3.0.10, `quote` 1.0.47, `proc-macro2` 1.0.107, `unicode-ident` 1.0.27 (`unicode-ident` 는 추가로 Unicode-3.0 조건을 따르며, 그 표 자료는 컴파일된 코드에만 영향을 줍니다.)
- 저작권 표기: `memchr` 은 "Copyright (c) 2015 Andrew Gallant", `windows-sys`·`windows-targets`·`windows_x86_64_msvc` 는 "Copyright (c) Microsoft Corporation." 입니다. 나머지 크레이트의 `LICENSE-MIT` 에는 허락 고지만 있고 저작권자 줄이 없습니다. 각 크레이트의 원문은 해당 크레이트 저장소(crates.io 등록 페이지에서 연결)에 있습니다.
- 라이선스 원문: 아래는 위 크레이트의 `LICENSE-MIT` 허락 고지를 영문 그대로 옮긴 것입니다.

```text
Permission is hereby granted, free of charge, to any
person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the
Software without restriction, including without
limitation the rights to use, copy, modify, merge,
publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software
is furnished to do so, subject to the following
conditions:

The above copyright notice and this permission notice
shall be included in all copies or substantial portions
of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF
ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED
TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT
SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY
CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR
IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
DEALINGS IN THE SOFTWARE.
```
