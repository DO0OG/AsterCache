[English](DEVELOPMENT.md) | **한국어**

# 개발

> 개발자용 문서입니다. 빌드, 테스트, 코드 구성을 설명합니다. 사용자는 [README](../README.ko.md)에서 시작하십시오.

## 직접 빌드

.NET 10 SDK 로 세 실행 파일을 게시합니다. 게시 결과는 `csharp\publish\` 아래에 생기며 Git 에서 무시합니다. 저장소의 `csharp/global.json` 은 SDK 10.0.400 을 씁니다(latestPatch).

```bat
dotnet publish csharp\src\AsterCache.Cli\AsterCache.Cli.csproj -c Release -r win-x64 --self-contained -o csharp\publish\cli
dotnet publish csharp\src\AsterCache.Service\AsterCache.Service.csproj -c Release -r win-x64 --self-contained -o csharp\publish\service
dotnet publish csharp\src\AsterCache.Tray\AsterCache.Tray.csproj -c Release -r win-x64 --self-contained -o csharp\publish\gui
```

- `csharp\publish\cli\aster.exe` 는 명령행 도구입니다.
- `csharp\publish\gui\AsterCache.Tray.exe` 는 관리 창입니다.
- 서비스는 관리자 PowerShell 에서 설치합니다.

```powershell
csharp\scripts\cs_service.ps1 -Action install
```

## 설치 프로그램 빌드

릴리스 워크플로가 설치 프로그램을 GitHub 릴리스에 `.exe` 로 첨부합니다. 설치본 정의는 [csharp/README.ko.md](../csharp/README.ko.md) 에 있습니다. 직접 빌드할 때는 다음과 같이 합니다.

```bat
ISCC.exe /DAppDir=<관리 창 publish 경로> /DAppVersion=<버전> csharp\packaging\windows\aster.iss
```

상주 서비스 실행 파일 `AsterCache.Resident.exe` 도 `/DAppDir` 폴더에 있어야 설치 프로그램에 들어갑니다.

## 빌드와 테스트

```bat
dotnet build csharp/AsterCache.sln -c Release
dotnet test csharp/AsterCache.sln -c Release --filter "Category!=Live"
dotnet format csharp/AsterCache.sln --verify-no-changes
py -3.12 -m unittest discover -s tests
```

- `Category=Live` 테스트는 `D:\AsterBench` 와 Python 참조 구현이 필요하므로 위에서 제외했습니다.
- Python 참조 구현은 Python 3.11 이상이며 외부 패키지가 없습니다. Python 3.11.4 와 3.12.10 에서 검증했습니다. 명령과 구성은 [PYTHON_TOOLS.ko.md](PYTHON_TOOLS.ko.md) 를 보십시오.
- README 스크린샷을 다시 만들려면 `AsterCache.Tray.exe --smoke --screenshot <png> [--tab 0..3] [--theme light|dark] [--lang ko|en] [--data-dir <폴더>]` 를 실행합니다. 자세한 내용은 [csharp/README.ko.md](../csharp/README.ko.md) 에 있습니다.

Rust 상주 서비스(`rust/`, 도구 체인 1.81)는 `rust` 폴더에서 CI 와 같은 순서로 테스트하고 빌드합니다.

```bat
cargo fmt --check
cargo clippy --all-targets --locked -- -D warnings
cargo test --locked
cargo build --release --locked
```

- 산출물 `rust\target\release\astercache-resident.exe` 는 이름을 `AsterCache.Resident.exe` 로 바꿔 관리 창 게시 폴더(`csharp\publish\gui`)에 넣습니다. 설치 프로그램은 그 폴더(`AppDir`)의 파일을 씁니다.
- 게시 워크플로는 Rust 1.81.0 으로 같은 빌드를 합니다(`.github/workflows/csharp-release.yml`). cargo 는 대상 이름의 점을 받지 않으므로 빌드 이름과 배포 이름을 나눕니다.
- 상주 서비스 실행 파일의 제품 버전은 환경 변수 `ASTERCACHE_VERSION`(`버전+커밋`)으로 정하며 `rust/resident/build.rs` 가 버전 리소스로 넣습니다. 없으면 패키지 버전에 현재 커밋을 붙입니다. Rust CI(`0.0.0-ci+<커밋>`)와 게시 워크플로가 `ProductVersion`·`FileVersion`·`ProductName` 을 확인합니다.
- 가변 파일 판정의 공통 사례는 `testdata/volatile_file_cases.json` 이고, 상주 서비스의 `rust/resident/src/os/watch.rs` 테스트가 그 가운데 Rust 사례를 대조합니다. C# 쪽 판정(`VolatileFiles`)도 같은 공통 파일을 따르며 데이터 주도 테스트가 공통 파일의 C# 대상 사례를 실행합니다(이슈 #462). 사유는 나뉘어 있어, 확인된 교체는 파일 ID 가 바뀐 경우만이고, ChangeTime 만 바뀐 파일은 묶음 변경에서 제외되며 우선하는 표시 사유가 없을 때 단독 변경으로 표시합니다.

## 프로젝트

`csharp/AsterCache.sln` 에는 명령행 도구, 트레이, 기록 서비스가 있고, Rust 상주 서비스는 `rust/` 에서 따로 빌드합니다. C# 프로젝트는 `csharp/src/` 아래에 있으며, Core ← Windows ← Tracer·Prefetch ← Service ← Cli·Tray 순서로 참조합니다. 테스트는 `csharp/tests/AsterCache.Tests` 에 있습니다.

| 프로젝트 | 산출물 | 역할과 주요 파일 |
|---|---|---|
| `AsterCache.Core` | 라이브러리 | 플랫폼과 무관한 규칙입니다. 계획(`Plan/HotSet.cs`, `ZoneAllocator.cs`, `PlanFile.cs`), 읽기 전용 재배치 추정(`Plan/RelocationEstimate.cs`), ORBIT 계획기(`Plan/Orbit/OrbitPlanner.cs`), 재배치 실행·저널·되돌리기(`Apply/Applier.cs`, `Journal.cs`, `Reverter.cs`, `LayoutVerifier.cs`), 설정(`Settings/SettingsStore.cs`, `ConfigEditor.cs`), 안티치트 판정과 기능별 정책표(`Discovery/AntiCheat.cs`, `Capabilities.cs`), 엔진 프로필(`Profiles/engines.json`), SSD 보조 저장(`Tier/`), 화면 문구(`I18n/`) |
| `AsterCache.Windows` | 라이브러리 | Win32 호출입니다. NTFS 클러스터 이동(`NtfsVolume.cs`, `FSCTL_MOVE_FILE`), 파일 물리 배치 조회(`FileLayout.cs`), 읽기 전용 매핑과 `PrefetchVirtualMemory`(`FileMapping.cs`, `FilePin.cs`), 캐시를 거치지 않는 읽기(`UnbufferedReader.cs`), 캐시 적중 표본(`CacheProbe.cs`), 디스크 종류와 볼륨의 물리 디스크(`DiskInfo.cs`, `VolumeDisks.cs`), Windows 프리페치 `.pf`(`PrefetchFiles.cs`), 런처 라이브러리(`LauncherScan.cs`) |
| `AsterCache.Tracer` | 라이브러리 | ETW 기록입니다. 실시간 커널 세션(`LiveSession.cs`, `KernelCollector.cs`), `.etl` 변환(`EtlReader.cs`), 추적 기록 생성·저장(`TraceBuilder.cs`, `TraceWriter.cs`) |
| `AsterCache.Prefetch` | 라이브러리 | 읽기 엔진입니다. 재배치 영역(기록된 블록을 옮겨 모은 연속 영역) 스트림(`ZoneStreamer.cs`), 폴더 전체 예열(`FolderWarm.cs`), 첫 실행 선행 읽기(`ReadAhead.cs`, 실험 기능, 기본 꺼짐) |
| `AsterCache.Service` | `AsterCache.Service.exe` | Windows 서비스입니다. 아래 "서비스 안의 구성" 의 기능이 여기에 있습니다(이 빌드의 설치 서비스는 기록 전용이라 자동 재배치와 예열은 실행하지 않습니다). |
| `AsterCache.Cli` | `aster.exe` | 명령행입니다. `Commands/` 에 plan, trace, apply, revert, prefetch, prewarm, status, discover, tier, orbit, profile 등이 있습니다. `plan estimate` 는 물리 배치 조회 결과를 Core 추정기에 연결합니다. |
| `AsterCache.Tray` | `AsterCache.Tray.exe` | Avalonia 관리 창과 트레이 아이콘, 알림, 자동 업데이트(`Update/`)입니다. |

## 읽기 전용 재배치 추정

`aster plan estimate --io-summary <파일> [--io-summary <파일> ...] --origin-root <게임 폴더> [--plan <파일>] [--zone-mib 2048,4096,...] [--zone-start-lcn N] [--evaluate-io-summary <파일> ...] [--position-base-ms 6] [--position-full-ms 12] [--transfer-mbps 150] [--session-decay 0.7]` 은 지정한 게임 폴더에 대해 안티치트 표시와 게임 실행 여부를 확인한 뒤 물리 집계와 현재 파일 메타데이터·배치를 조회합니다. 폴더 밖 집계 파일은 사용하지 않고 건수를 냅니다. Windows 배치 스냅샷은 `IoLayoutScan` 의 재해석 지점·NTFS 조건과 `FileLayout`, `VolumeDisks`, `FileGuards` 를 재사용합니다. 스파스 속성만 있는 파일은 재배치와 같게 옮길 수 있는 파일로 보고 할당 구간만 세므로, 구멍에 걸친 블록은 위치가 없어 구간 없음으로 분류합니다. 스파스 속성에 다른 제외 속성이 함께 있으면 옮길 수 없는 파일로 둡니다. 세션 중복 제거·블록 합계·선정·순서 계산은 파일 시스템에 접근하지 않는 `Plan/RelocationEstimate.cs`(읽기 구간과 헤드 위치 이동 시간 모형은 `RelocationEstimateSegments.cs`, 헤드 이동 절감 선정은 `RelocationEstimateLinkGain.cs`)에서 합니다. 게임 파일 내용은 읽지 않으며 계획이나 저널도 쓰지 않습니다.

JSON 의 `inputs` 는 집계별 결과이고 `combined` 는 세션 중복을 제거한 합친 결과입니다. `files_outside_origin_root` 는 게임 폴더 밖 파일 수입니다. `classification` 에는 이동 가능, 사유별 이동 불가, 세션 중 변경, 없는 파일·구간, 배치 조회 불가 블록 수치가 있습니다. `plan_coverage` 는 `PlanFile.Order` 의 파일 논리 범위와 블록 범위의 겹침으로 안·밖·알 수 없음을 내며, 지금 물리 배치와는 무관합니다. `zones[].current_zone_coverage` 는 재배치 영역 크기별 현재 물리 배치를 따로 집계하고, 블록의 모든 물리 조각이 재배치 영역 안에 있을 때만 안으로 셉니다. 각 범위는 블록 수·요청 수·읽기 바이트·지연 합을 포함합니다. `current_policy` 는 속성상 이동 가능한 합계에서 정책 후보, 사유별 제외, 판정 불가를 나눕니다. `paging` 은 `requests > paging_requests` 인 블록과 페이징 전용 블록을 분류하며 읽기 방식은 `unknown` 으로 표시합니다. `sequence` 는 블록별 물리 조각의 논리 순서로 이동 거리를 계산하고 블록 내부 조각 사이 거리도 포함합니다. `zones` 의 선정 예산·이동량·필요 연속 공간·가상 배치 간격은 짧은 마지막 블록도 클러스터 점유 길이를 씁니다. 선정 결과에는 읽기 바이트·지연 비율이 있습니다. `policy_exclusion_source` 는 `trace_marks`, `plan`, `unavailable` 중 정보 출처를 표시합니다. `zone_starts` 는 볼륨 기준 LCN, 조회 가능한 경우 디스크 바이트 위치, 시작점을 인자·계획·기본 LCN 0 중 어디서 가져왔는지 보여 줍니다. 볼륨의 클러스터 크기와 재배치 영역 시작은 그 볼륨에서 처음 얻은 유효한 조회 결과(클러스터 크기 0 초과, 디스크 구간 1개)로 정하며, 그런 결과가 없는 볼륨은 목록에 없습니다. `plan_zone_clusters` 는 계획이 그 볼륨의 것일 때 계획의 재배치 영역 클러스터 수입니다. `notes` 에는 재배치 영역이 시작 위치에서 연속으로 비어 있다고 가정하며 계획이 미리 정해 둔 목표 위치는 재배치 영역 안으로 세지 않는다는 점을 적습니다. 클러스터가 64 KiB 블록보다 큰 볼륨의 파일 블록은 `layout_unavailable`(사유 `cluster_larger_than_block`)로 분류합니다. `--origin-root` 는 존재하는 폴더여야 합니다.

헤드 이동 절감 선정(`by_link_gain`)은 읽기 구간 사이의 헤드 이동을 줄이는 효과를 계산해 구간을 고릅니다. 장치마다 플레이를 최근 것부터 이어 붙인 블록 순서(`RecencyLine`)에서 블록을 읽기 구간으로 묶습니다. 구간 연결은 한 구간의 끝에서 다음 구간의 시작으로 가는 헤드 이동입니다. 위치를 모르는 블록이나 볼륨 변경이 블록 순서를 끊고, 한 블록 안의 조각이 이어지지 않는 곳에서도 구간이 나뉩니다. 한 블록 안의 끊김으로 이어진 구간들은 선정 단위 하나이며, 그 단위를 고르면 그 연결의 이득은 항상 실현됩니다. `LinkGainSolver` 는 값 λ 마다 `넣음[i] = max(뺌[i-1], 넣음[i-1] + g_i) - λ × s_i`, `뺌[i] = max(뺌[i-1], 넣음[i-1])` 를 앞에서부터 한 번 계산하고, λ 를 48회 이분 탐색해 예산 안에 드는 가장 작은 λ 의 선정 결과를 냅니다. 예산이 고를 수 있는 구간 전체 이상이면 그 전체를 고릅니다. 같은 값이면 단위를 빼는 쪽을 택하므로 해시나 입력 순서와 무관하게 결과가 같습니다. 한계: 예산에 맞춰 찾은 선정 결과가 예산을 다 쓰지 못할 수 있습니다(구간이 길수록 바이트당 이득이 커지면 최적 선정이 바이트당 값 곡선 밖에 있을 수 있으며, 테스트는 전수 탐색과 비교해 상한을 확인합니다). 또 `CalibrationReader` 는 파일 형식을 확인한 뒤 `OrbitCalibration` 이 파일을 다시 읽으므로, 두 번 읽는 사이에 내용이 깨진 파일로 바뀌면 걸러내지 못합니다(서비스는 다 쓴 임시 파일의 이름을 바꿔 교체하므로 드뭅니다). 세 선정 기준은 후보 조건(`IsSelectable`)이 같습니다. 모든 선정은 `by_link_gain` 이 쓰는 최신순 블록 순서로 재배치 영역에 놓이므로, 학습 쪽 모형 값과 `Evaluate` 는 같은 위치를 씁니다. 구간의 가중치 합과 블록 수는 그 구간에 물리적으로 든 모든 블록을 세며, 블록 안에서 조각이 끊긴 블록은 앞뒤 두 구간에 들어 있으므로 그 끊김 연결의 평균에서만 한 번 뺍니다. 플레이는 최근 것부터 이어 붙이고(`RecencyLine`), 블록 가중치는 플레이 가중치(1, 감쇠, 감쇠², …)의 합, 연결 가중치는 양쪽 구간 블록 가중치의 평균입니다. `--evaluate-io-summary` 플레이는 `Evaluate` 가 선정 단계에서 계산한 가상 배치 위치를 블록에 적용해 지표만 계산하며, 그 결과를 선정에 되돌려 쓰지 않습니다. 헤드 위치 이동 시간 모형은 `RelocationEstimateModel` 입니다. 보정 전송률은 `CalibrationReader` 가 `disk_model.json` 의 형식을 먼저 확인한 뒤 읽습니다. 형식이 맞지 않는 파일은 보정 로더가 `.bad` 이름으로 옮기는 일이 없도록 이 읽기에서는 사용하지 않습니다.

## 읽기 전용 로딩 구간 예열 평가

`aster prewarm-eval` 은 기록 파일과 파일의 물리 배치를 읽기만 하여 로딩 구간별 예열 방식을 비교합니다. 구간 분리, 구간별 예열 범위 목록(예열할 파일 범위의 목록) 선정, 인접 범위 병합과 예상 읽기 시간 계산, 메모리 예산 적용, 방식별 평가는 파일 시스템에 접근하지 않는 `AsterCache.Core/Trace/LoadPhaseSet.cs`, `LoadPhasePlan.cs`, `LoadPhaseEval.cs` 에서 하고, 기록 파일 읽기와 파일 속성·배치 조회와 출력은 `AsterCache.Cli/Commands/PrewarmEvalCommand.cs` 에서 합니다. 서비스는 이 계산을 부르지 않으며 게임 데이터 파일은 읽지 않습니다. 사용법은 [USAGE](USAGE.ko.md) 에 있습니다.

## 서비스 안의 구성

`csharp/src/AsterCache.Service/` 의 파일입니다.

| 구성 | 주요 파일 | 하는 일 |
|---|---|---|
| 서비스 본체 | `Program.cs`, `Worker.cs` | Windows 서비스 `AsterCache` 로 상주합니다. 게임 시작 감지, 정기 배치 검사와 재적용(`auto.relocate` 를 켠 경우, 꺼져 있으면 중단된 이동의 뒤처리만), 설정 다시 읽기(5초마다)를 돌리고 아래 구성을 붙입니다. 외부 명령을 받는 통로(IPC)는 없고, 설정 파일과 계획 폴더 말고는 데이터 폴더의 자기 상태 파일(아래 "데이터 폴더" 표)만 읽습니다. |
| 상주 서비스(Rust) | `rust/resident/src/` 의 `engine.rs`, `plan_io.rs`, `plan.rs`, `guarded_walk.rs`, `os/guarded_read.rs`, `os/disk.rs`, `reread_rules.rs`, `os/reread.rs`, `engine/idle_keep.rs`, `engine/rewarm.rs`, `rewarm_gap.rs`, `os/power.rs` (측정 예제 `guard_lab.rs`, `oplock_gap.rs` 는 `rust/resident/examples/` 에 있으며 제품 명령이 아니고 CI 에서 돌지 않습니다) | Windows 서비스 `AsterCacheResident`(실행 파일 `AsterCache.Resident.exe`)입니다. 계획 파일 `resident_plan.json` 을 읽습니다. 게임이 실행 중이 아닐 때는 `os/guarded_read.rs` 와 `guarded_walk.rs` 가 파일을 매핑하지 않고 첫 로딩 범위 목록을 파일 캐시에 미리 읽고(예열), 캐시 점검(표본을 읽어 범위 목록이 파일 캐시에 남아 있는지 확인하는 일)을 합니다. 계획 순서에서 같은 파일의 연속된 읽기 범위는 비동기 I/O 용 파일 핸들 하나로 처리하며, 그 파일이 뒤에서 다시 나타나면 다시 열 수 있습니다. 핸들은 `CreateFile2` 에 `FILE_FLAG_OPEN_REQUIRING_OPLOCK` 을 주어 열고(oplock 요청이 끝나기 전에 다른 프로그램이 그 파일을 열면 실패하지 않고 기다림, `CreateFileW` 로는 효과가 없음), 열자마자 같은 핸들에 RWH oplock 을 요청하며, 파일 캐시를 거치는 64 KiB 단위로 계획 파일의 범위 순서대로 읽습니다. 다른 프로그램이 그 파일을 열거나 바꾸려 해서 oplock 해제 요청을 받으면, 진행 중인 읽기의 취소를 요청하고 핸들을 닫은 뒤 제한 시간 안에 읽기의 완료를 확인합니다. oplock 을 받지 못한 파일과 읽는 중에 oplock 해제 요청을 받은 파일은 건너뛰고 회차 끝에 한 번 다시 시도합니다. 읽기 직후 `OVERLAPPED.Internal` 의 상태로 캐시 적중과 디스크 읽기를 가리며, 읽은 양과 하루 읽기 예산에는 디스크 읽기를 세고 캐시 미스 비율은 실제로 읽은 표본 가운데 캐시에 없던 표본의 비율입니다(하드 폴트 수 × 64 KiB 로 어림하지 않음). 게임이 실행 중이 아닐 때의 읽기는 분류 시점에 이미 완료됐고 호출부터 그 시점까지 1 ms(`CACHE_HIT_MAX_MS`) 미만이면 캐시 적중이고 나머지는 디스크 읽기입니다. 게임 중 다시 읽기는 읽기 직후 완료돼 있어야 하고, 호출 뒤 대기 중(pending)이 아니었으면 호출이 1 ms 미만, 대기 중이었으면 분류 시점까지 0.1 ms(`REREAD_PENDING_HIT_MAX_MS`) 미만이어야 캐시 적중입니다(`is_cache_hit`). 대기 중이었고 분류 시점에 완료돼 있었지만 0.1 ms 이상 1 ms 미만이면 판정 보류입니다(`is_undecided`): 적중으로 세지 않고 요청 길이를 16 MiB 상한에 세며 그 회차에서 그 범위의 나머지는 읽지 않지만, 범위를 제외하지 않아 다음 회차에 다시 후보가 됩니다. 범위마다 회차의 최종 판정을 한 번만 반영하며(첫 표본이 적중이어도 본문 요청이 판정 보류면 보류), 같은 범위가 판정 보류를 연달아 3번(`REREAD_UNDECIDED_LIMIT`) 받거나, 1 ms 이상 걸리거나, 분류 시점에 완료돼 있지 않으면 미확인으로 보고 그 범위를 그 플레이에서 제외합니다. 미확인이어도 읽기가 분류 시점에 이미 완료돼 있었으면(스레드가 밀려 늦었을 수 있음) 바로 제외하지 않고 같은 범위의 마지막 페이지에서 4 KiB 표본을 한 번 더 읽습니다(회차마다 범위당 한 번이며, 첫 표본과 겹치지 않는 페이지가 없는 한 페이지 범위는 재확인하지 않음). 둘째 표본이 적중이면 그 범위를 계속 읽고, 판정 보류면 위 규칙을 따르고, 미확인이면 제외하며, 두 표본 모두 16 MiB 상한에 셉니다. 둘째 표본을 발행하기 전에 회차가 취소되거나 한도에 걸리면 재확인으로 세지 않고 첫 표본의 판정(제외)을 유지합니다. 둘째 표본을 실제로 발행한 횟수와 그중 적중한 횟수는 `reread_rechecks`, `reread_rechecks_survived` 와 플레이 끝 로그 줄의 `rechecked 적중한 수/재확인 수` 에 남습니다. 판정 보류 표본 수는 `reread_undecided_samples` 와 플레이 끝 로그 줄의 `undecided` 에 남으며, 이 값이 크면 적중 기준을 다시 봐야 합니다. 비동기 핸들로 파일 캐시에서 읽으면 반환 때 대기 중으로 보이는데 7개 조건에서 최대 0.034 ms 에 끝났고, 캐시에 없는 4 KiB 읽기는 0.108 ms 이상 걸리고 반환 직후에는 완료돼 있지 않았습니다(`examples/reread_class_lab.rs`). 시간으로 판정하는 방식의 한계: 플레이당 16 MiB 상한은 적중으로 확인되지 않은 요청의 길이를 센 값이며, 호출 안에서 1 ms 미만에 끝나거나 대기 중으로 반환한 뒤 0.1 ms 안에 끝난 디스크 읽기(하드디스크 내장 캐시가 답한 경우 등)는 적중으로 세어져 이 상한과 하루 읽기 예산에 들어가지 않을 수 있습니다. 대상 하드디스크(D:)에서의 실측: 게임 파일이 아닌 범위 목록 밖의 `.xsub` 파일(911 MiB) 전체에 고르게 흩은 4 KiB 표본 200개를 처음 읽었을 때 적중 1건(파일 맨 앞), 판정 보류 0건, 미확인 199건(모두 분류 시점에 완료돼 있지 않음)이었고 판정에 쓴 시간(`issue_ms`, `checked_ms`)은 최댓값 0.043 ms, 완료까지 걸린 시간은 최솟값 0.022 ms·중앙값 6.3 ms·99% 9.1 ms·최댓값 29 ms 였습니다. 바로 다시 읽은 200개는 모두 적중이었고 판정 시간 최댓값은 0.010 ms 였습니다. 캐시 점검은 최대 4 KiB 표본 64개를 고르며(범위 목록의 누적 바이트를 64등분한 칸마다 하나이고, 칸 안의 위치는 점검 회차 번호와 칸 번호로 정해 회차마다 달라지게 합니다. 회차 번호의 시작값은 서비스를 시작한 시각에서 얻습니다. 위치가 늘 같으면 한 번 읽은 자리가 캐시에 들어와 이후 점검에서 범위 목록의 나머지가 캐시에 없어도 캐시 미스 0% 로 나옵니다), 캐시에 없는 표본 하나는 64 KiB(`PROBE_MISS_COST_BYTES`)로 계산합니다. 실제로 읽은 표본이 절반 미만이면 `missing_ratio` 가 모름이 되어 다시 예열할지 정하지 않고, 그 밖에는 본 표본 가운데 하나라도 캐시에 없으면 `needs_rewarm` 이 예열을 요청합니다(`probe_rules.rs`). 캐시 점검은 회차 단위로 진행합니다(`warm_rules.rs` 의 `ProbeRound`, `probe_order`). 다음 회차는 직전 회차를 시작한 때부터 `PROBE_EVERY_MS`(10분) 뒤와 플레이가 끝나고 `PLAY_END_PROBE_DELAY_MS`(60초) 뒤로 예약하며(더 이른 예약은 그대로 둡니다), 서비스 시작, 새 계획 파일 세대, 날짜(UTC) 바뀜에서는 유휴 작업이 가능해지는 대로 시작합니다. 회차는 점검할 수 있는 게임(예열할 범위 목록이 허용되고 변경 감시가 설정돼 있으며 일시 중지 상태가 아닌 게임)을 `last_play_end_filetime` 이 가장 최근인 것부터, 그 기록이 없는 게임은 계획 파일 순서대로 맨 뒤에 배치하고 호출마다 한 게임씩 점검합니다. 실행할 수 있는 예열 요청은 다음 게임의 점검보다 먼저 처리하고, 디스크 성능 카운터는 열었지만 점검을 시작하려는 때 디스크가 바쁘거나 상태를 판정하지 못한 게임(`ProbeStart::DiskBusy`)은 `ProbeRound::defer` 로 되돌려 같은 회차에서 5초 이상(이어서 시작하지 못하면 10초, 20초, 40초, 최대 `PROBE_RETRY_MS` 60초, 디스크가 바쁠 때 예열의 재시도 간격과 같음) 지난 뒤 그 회차에서 아직 점검하지 않은 게임 다음에 다시 꺼냅니다. 새 회차가 시작되면 `ProbeRound::begin` 이 그 재시도 목록을 비웁니다. 디스크 성능 카운터가 열리지 않았거나 예산이 없는 등 다른 이유로 건너뛴 게임은 다음 회차에 봅니다. 점검이 낸 요청(`enqueue_warm_from_probe`)은 이미 기다리는 요청의 재시도 시각을 바꾸지 않습니다. 게임을 지정한 예열 요청이 끝까지 진행됐는데 디스크에서 읽은 것이 0 바이트였으면, 그 예열이 끝난 때부터 `NO_GAIN_LIFT_PAUSE_MS`(60분) 동안 그 게임의 캐시 점검은 예열을 요청하지 않습니다. 새 세대나 그 게임의 런처 시작이 이 일시 중지를 해제하고, 그 조건에 맞지 않는 뒤의 예열도 일시 중지를 지웁니다. 범위 목록의 `idle_only` 항목(아래 `resident_plan.json` 행)은 게임이 실행 중이 아닐 때의 예열에서만, 첫 로딩 범위, 경기 중 로딩 구간의 범위(`match_ranges`, 첫 긴 로딩이 끝난 뒤 경기 중에 읽힌 범위), 그 범위들의 재시도 다음에 읽습니다. 캐시 점검과 게임 중 다시 읽기에는 쓰지 않습니다. 이런 파일을 열기 직전마다 `before_open` 이 프로세스 표본을 새로 수집합니다. 등록 게임이 있으면 예열을 멈추고, 런처만 있으면 멈추지 않으며, 완전한 표본을 수집할 수 없으면 그 파일을 건너뜁니다. 열린 핸들에서 파일 ID·길이·수정 시각을 대조하고, 파일에 `change_time_filetime` 이 있으면 ChangeTime 도 대조합니다. 현재 감시 세대에서 이런 파일에만 귀속된 변경 알림은 그 파일의 예열을 30분 동안 일시 중지하고 그 플레이의 다시 읽기는 멈추지 않으며, 이전 세대의 알림은 범위 목록 파일의 변경으로 다루고 이런 파일이 든 폴더의 생성·삭제·이름 변경은 게임 전체의 변경으로 봅니다. 물리 디스크마다 하루 상한은 `DAILY_DISK_READ_BYTES`(64 GiB, UTC 기준 하루)이고, 배경 읽기는 그 절반인 `BACKGROUND_DAILY_DISK_READ_BYTES`(32 GiB)까지만 읽습니다. 게임별 할당량은 없습니다. 이 상한은 같은 범위를 반복해서 읽는 결함이 났을 때 읽기를 멈추기 위한 것입니다. 읽기 종류(`ReadKind`)는 요청을 만든 자리에서 정하고 예열이 끝날 때까지 들고 갑니다. 런처 실행과 서비스 제어 코드 128 이 만든 예열 요청은 플레이 직전(`BeforePlay`), 그 밖의 읽기는 배경(`Background`)이며, 표시는 그 요청에만 붙고 같은 게임의 다른 요청에는 영향을 주지 않습니다. 두 종류는 같은 디스크 합계에 세고 배경 읽기는 `state.json` 의 `background_bytes_today` 에도 셉니다. 멈춘 사유는 허용량을 줄인 조건에 맞춰 배경 상한(`background_daily_read_budget_exhausted`), 디스크 전체 상한(`read_budget_exhausted`), 가용 메모리 부족 순으로 고릅니다(`allowance_stop`). 게임 실행 중 다시 읽기는 남은 허용량이 0 이어도 회차를 발행하고 디스크로 간 요청을 센 뒤에 상한을 확인합니다. 게임 실행 중 디스크로 가는 양은 플레이당 미확인 요청 16 MiB 로 묶여 있어 상한을 넘는 양도 그만큼입니다. 지금까지의 멈춤 조건(게임 시작, 디스크가 바쁨, 가용 메모리 하한, 읽기 예산, 계획 파일 변경, 서비스 정지)에 더해, 캐시에 없던 읽기(64 KiB 든 4 KiB 든)가 250 ms 이상 걸린 일이 최근 64번 안에 두 번이면 디스크가 바쁜 것으로 보며, 같은 줄에서 `disk_busy` 뒤 괄호에 이유를 표시합니다(`walk_stops.rs` 의 `BusyCause`: `other_io`, `observation`, `observation_failed`, `slow_read`). 예열하는 동안 `os/disk.rs` 가 100 ms 마다 디스크 성능 누계를 읽고(`IOCTL_DISK_PERFORMANCE` 는 감시를 여는 동안 켜 두고, 닫을 때 조회한 횟수만큼 끕니다. 조회마다 끄면 드라이버가 세지 않아 누계가 거의 움직이지 않기 때문), 지난 0.5~1초 동안의 디스크 읽기에서 서비스 자신의 읽기를 뺀 값과 디스크 쓰기의 합이 초당 2 MiB(`FOREIGN_BUSY_BYTES_PER_SEC`) 이상이면 예열을 멈춥니다(`warm_rules.rs` 의 `ForeignLoadWindow`). I/O 우선순위는 읽기 스레드의 I/O 우선순위를 낮추지 않고 파일 핸들의 낮은 우선순위 힌트로 낮춥니다(값은 `constants.rs`). 게임이 실행되면 게임 중 다시 읽기를 시작합니다. 파일을 매핑하지 않고 게임 시작 시 접근도 하지 않습니다(`touch_walk.rs`, `hold_rules.rs`, `staged_release.rs`, `os/mapping.rs` 는 삭제했습니다). `reread_rules.rs` 는 계획 파일의 첫 로딩 범위(`ranges`)와 경기 중 로딩 구간의 범위(`match_ranges`) 가운데 서비스를 시작한 뒤 예열이 끝까지 간 부분(`note_prewarmed`)만 후보로 삼아, 대기 목록에 다시 들어가도록 읽을 회차를 정합니다. 기준 표본 이후의 대기 목록 재사용량이 0.25 × (기준 표본의 대기 목록 크기 − 이번에 고른 바이트 수) 이상일 때이고, 회차 사이는 2초 이상입니다. 재사용량이 이에 못 미쳐도 마지막 발행(발행한 적이 없으면 첫 대기 목록 표본) 뒤 30초(`REREAD_MAX_IDLE_MS`)가 지나면 회차를 냅니다. 고르는 범위와 순서, 압박일 때의 건너뜀은 같습니다. 플레이를 시작하거나 일시 중지에서 재개한 뒤의 첫 회차(`rounds_since_start` 가 0)와, 직전 회차가 회차 상한으로 다음에 넘긴 범위가 후보에 남아 있는 동안의 회차는 재사용량 문턱과 30초 기준을 기다리지 않고 기준 표본 뒤 최소 간격(2초)이 지나면 냅니다(`IssueTrigger::FirstRound`, `IssueTrigger::ResumedRanges`). 시작할 때 게임이 5초에 80 MiB 넘게 읽고 있으면 다시 읽기를 미루고, 읽기 속도가 내려간 뒤 시작합니다(`start_retry_after_load`). 미뤄진 동안 처리된 업데이트 프로세스나 파일 변경처럼 시작 직후 멈출 사유가 이미 있으면 시작하지 않고 그 사유를 `no_action_reason` 에 남깁니다. 플레이당 디스크로 간 요청의 합이 16 MiB 를 넘게 되는 요청은 내지 않고 그 플레이의 다시 읽기를 멈추며, 캐시에서 끝난 요청까지 합친 요청 바이트는 플레이당 64 GiB 로 상한을 두되 회차 사이에 확인하므로 마지막 회차가 넘을 수 있습니다. 두 회차 잇달아 디스크로 간 요청이 있어도 일시 중지하지 않습니다. 한 회차에서 캐시 미스가 연속 4개 범위(`REREAD_SURGE_MISS_RANGES`)에서 나오면(반환 때 대기 중이던 확인되지 않은 요청은 포함하고 판정 보류는 제외) 그 회차의 나머지 읽기를 멈추고 남은 범위를 다음 회차로 넘기며(`update_miss_streak`), 이어서 작업 스레드가 밀려난 경계(대기 목록에서 이미 재사용된 범위와 아직 남은 범위를 가르는 순번)를 찾습니다(`os/reread.rs` 의 `search_boundary`). 순번은 범위마다 마지막으로 캐시에 있다고 확인된 때를 나타내며 `reread_rules.rs` 의 `SeqMap` 이 관리합니다: 시작할 때 예열이 범위를 끝낸 실제 순서(`GuardedReport::completed_ranges`, 범위 목록 지문이 다르면 `warm_ranges` 의 순서)대로 작은 순번을 주고, 회차에서 범위 전체가 캐시 적중으로 읽힌 범위(`RereadOutcome::hit_ranges`)는 그때마다 늘어나는 더 큰 순번을 받습니다. 제외되지 않은 후보를 순번 오름차순으로 넘겨 `BoundarySearch` 가 가운데 후보의 4 KiB 표본을 이분 탐색(최대 `REREAD_BOUNDARY_MAX_STEPS` 16단계, 요청 64 KiB 이하)하고, 경계보다 순번이 작은 후보는 표본 없이 모두 그 플레이의 제외 목록에 넣습니다. 표본 요청은 최근 600초 16 MiB 상한과 하루 상한에 세고, 탐색은 `REREAD_BOUNDARY_MIN_INTERVAL_MS`(30초)에 한 번까지만 합니다. 그 안에 연속 미스가 다시 나오면 `consecutive_miss_ranges_again_within_30_s` 로 일시 중지합니다. 한계: 게임이 직접 다시 읽은 범위와, 일부만 읽혔거나 재확인 표본만 적중해 옛 순번을 유지한 범위는 순번이 낡아 캐시에 있어도 경계보다 오래된 것으로 보여 제외될 수 있고(손해는 유지 대상에서 빠지는 것뿐), 재사용 순서가 정확히 순번대로가 아니라서 경계 근처 범위는 개별 미스로 제외될 수 있습니다. 취소가 끝나는 데 100 ms 를 넘으면 일시 중지합니다. 메모리 부족 알림 중, 커밋 여유 512 MiB 미만(`REREAD_COMMIT_HEADROOM_MIN_MIB`), 최근 5초에 페이지 파일에 16 MiB 이상 쓰임(`REREAD_PAGEFILE_WINDOW_MS`, `REREAD_PAGEFILE_WRITE_MIN_BYTES`)이면 회차를 건너뛰고, 알림 상태나 커밋 여유를 조회할 수 없거나 페이지 파일 표본이 모자라도 건너뛰며, 진행 중인 회차에서 이런 조건이 확인되면 그 회차를 취소합니다. 대기 목록 표본이 없거나 오래되면 새 회차를 건너뛰고, 회차가 도는 중에 그러면 그 플레이의 다시 읽기를 멈춥니다. 하루 읽기 예산에는 디스크로 간 것으로 분류한 요청만 청구하며, 그런 요청이 남은 예산보다 길면 멈춥니다. `os/reread.rs` 가 작업 스레드 하나에서 읽기·핸들 캐시 oplock(RH)을 건 버퍼드 읽기로 실행하며, 매핑이나 잠금을 쓰지 않고, 다른 프로그램이 공유 없이 열면 핸들을 바로 닫습니다. 핸들에는 낮은 입출력 우선순위 힌트를 걸고, 범위마다 먼저 4 KiB 표본(`REREAD_SAMPLE_BYTES`) 하나를 읽어 캐시에 있는지 보고, 이어서 `GUARDED_READ_BYTES`(64 KiB) 이하의 요청을 앞선 요청이 캐시 적중으로 확인된 뒤에만 냅니다. 캐시 적중으로 확인되지 않은 요청은 길이 전부를 플레이당 16 MiB 상한에 세고 그 범위를 그 플레이의 제외 목록에 넣으며, 그 수를 `reread_unconfirmed_requests` 에 남깁니다. 가용 메모리 하한(`AVAILABLE_FLOOR_MIB`, 4,096 MiB)은 새로 디스크를 읽는 예열에만 적용합니다. 게임 중 다시 읽기는 파일 캐시에 있는 범위만 읽어 가용 메모리를 낮추지 않으므로 가용 메모리가 하한 아래여도 계속합니다. 다시 읽기가 읽는 페이지는 대기 목록에 있어 가용 메모리에 포함되고, 서비스가 따로 쓰는 메모리는 파일을 열 때마다 할당하는 1 MiB 읽기 버퍼뿐입니다. 캐시에 없는 범위는 위의 표본 확인과 16 MiB 상한이 막습니다. 이 상한은 캐시 적중으로 확인되지 않은 요청의 길이를 합한 값이며, 실제로 디스크에서 읽힌 양을 증명하는 값은 아닙니다. 발행한 요청 바이트(`reread_requested_bytes`), 디스크로 간 것으로 분류한 요청 바이트(`reread_miss_request_bytes`), 완료가 확인된 캐시 적중 바이트(`reread_cache_hit_bytes`), 다시 읽기를 켠 때부터 멈출 때까지의 시간(`reread_active_seconds`), 회차 판단 결과별 횟수(`reread_decisions`: `baseline_reset`, `pressure_skip`, `no_range`, `min_gap_wait`, `threshold_wait`, `issue`, `issue_by_time`, `issue_first_round`, `issue_resumed_ranges`. `issue` 는 작업 요청이 수락된 회차만 세며, 발행하지 못한 경우는 `reread_skipped_reasons` 나 `reread_stop_reason` 에 남습니다), 고를 범위가 없던 마지막 판단 때의 후보 수(`reread_no_range_candidates_last`), 회차를 건너뛰거나 취소한 이유별 횟수(`reread_skipped_reasons`, 진행 중인 회차를 취소하면 `_during_round` 가 붙음), 멈춘 이유(`reread_stop_reason`)은 `resident\plays.jsonl` 에 적습니다. 게임이 끝날 때 회차가 도는 중이면 그 회차가 정산된 뒤 플레이 기록과 끝 로그 줄을 남깁니다. 서비스가 멈출 때는 취소한 회차의 결과를 최대 1초(`REREAD_SHUTDOWN_SETTLE_MS`) 기다린 뒤 그 시점까지 센 값을 저장합니다. 읽기 버퍼를 할당하지 못하면 그 회차를 멈춥니다. 출처가 `prior_ranges` 인 범위 목록은 게임이 실행 중이 아닐 때 읽기만 합니다. 이 빌드에서 추적과 기록은 옛 서비스가 맡습니다. 게임이 실행 중이 아닐 때의 캐시 유지(예열한 범위를 캐시에서만 다시 읽기)의 상태와 대상 선택·안전 검사·정산·재예열 요청은 `engine/idle_keep.rs` 에 있고, 회차 규칙은 `reread_rules.rs`, 전원 상태 조회는 `os/power.rs` 입니다. 회차 발행 규칙과 작업 스레드는 게임 중 캐시 유지와 함께 씁니다. |
| 시작 감지 | `ProcessWatching.cs`, `EtwProcessWatcher.cs` | 폴링(기본)이나 ETW 로 등록 게임과 런처의 실행을 알아챕니다. 안티치트 게임이 등록돼 있으면 설정이 `etw` 여도 폴링을 씁니다. |
| 자동 모드 | `AutoMode.cs` | 발견, 추적기, 재배치, SSD 보조 저장을 묶습니다(이 빌드의 설치 서비스는 기록 전용이라 재배치와 SSD 보조 저장은 실행하지 않습니다). |
| 발견 | `AutoRegistry.cs`, `ProfileFeed.cs`, `ProfileSupplement.cs` | 런처 라이브러리(1시간마다)와 읽기량 휴리스틱(2초마다)으로 게임을 찾아 `config.json` 에 등록합니다. 기록이 없는 게임의 배치 정보는 공유 프로필, Windows 프리페치 기록, 엔진 프로필, 폴더 전체 순으로 찾습니다. |
| 추적기 | `AutoTracer.cs`, `TracePhases.cs`, `LoadTiers.cs` | 등록 게임의 첫 실행부터 ETW 세션으로 읽기를 기록하고, 여러 번의 플레이를 합칩니다. 모든 플레이에서 반복해 읽힌 구간(common)을 따로 계산하고, 로딩 앞부분(tier0, 로딩 초반에 읽는 블록)을 정합니다. |
| 재배치 | `AutoRelocator.cs`, `AutoRelocator.Layout.cs`, `AutoRelocator.Repeat.cs`, `DriveRecovery.cs` | 기록으로 계획을 만들고, PC 가 유휴 상태이고 게임이 꺼져 있을 때 이동·검증합니다. 재배치 뒤에는 디스크 회복을 확인하고 곧바로 예열합니다. `AutoRelocator.Layout.cs` 는 범위 계획인 게임을 파일 단위 계획으로 옮기고, `AutoRelocator.Repeat.cs` 는 이미 놓은 조각을 다시 놓은 회차를 세어 7일 안에 세 번이면 그 게임의 재배치를 일시 중지합니다. |
| 예열과 순차 읽기 | `Prewarm.cs`, `Streaming.cs`, `Rewarm.cs`, `Prewarm.PartialRewarm.cs`, `Prewarm.ReadBudget.cs`, `DiskReadLedger.cs`, `Pinning.cs`, `KeepAwake.cs` | `Prewarmer` 가 (이전 C# 서비스 경로: 이 빌드의 설치 서비스는 실행하지 않음) 서비스 시작·런처 실행·게임 종료 뒤에 예열 순서와 RAM 예산을 정하고, `PrefetchStreamer` 가 `ZoneStreamer` 로 읽습니다. `GameDispatcher` 는 게임이 시작될 때의 시작 스트림을 맡습니다. `Rewarmer` 는 주기적으로 캐시 적중을 표본으로 확인해 캐시에서 밀려났으면 다시 예열하고, `PinKeeper` 는 예열한 페이지를 읽기 전용 매핑으로 열어 두며(고정, 선택), `KeepAwake` 는 HDD 가 절전으로 멈추지 않도록 작게 읽습니다(디스크 절전 방지 읽기). `DiskReadLedger` 는 게임 드라이브에서 읽은 양을 목적별로 최근 24시간 동안 합산하고, `Prewarm.ReadBudget.cs` 는 서비스가 주기적으로 시작한 읽기에 하루 상한(`auto.idle_read_gib_per_day`)을 적용하며, `Prewarm.PartialRewarm.cs` 는 일부만 예열한 목록의 앞부분을 다시 읽습니다. |
| ORBIT | `OrbitModel.cs`, `OrbitCalibration.cs`, `OrbitRuntime.cs`, `OrbitShadow.cs` | 로딩 시나리오(맵 로딩처럼 데이터가 함께 읽히는 단위. 코드와 파일에서는 `episode`) 모형(`<게임>.orbit.json`)과 디스크 보정(`disk_model.json`)을 만들고 적용하지 않고 계산만 하는 계획(`OrbitShadow.cs`)을 기록합니다. 서비스에서 디스크 자동 보정, 읽기 순서 변경, 변경 여부를 판정하는 자동 경로는 삭제했습니다. `aster orbit`·`aster orbit-bench`·`aster plan estimate` 가 쓰는 코드와, 추적 후 모델을 갱신하고 적용 없이 계획만 계산하도록 예약하는 기능은 남아 있습니다. |
| 디스크 읽기 조정·취소 | `DiskReadCoordinator.cs`, `GameExits.cs`, `BootQuiet.cs` | `DiskReadCoordinator` 는 물리 디스크마다 배경 읽기를 시작할 수 있는지 확인합니다. 같은 디스크에서 등록 게임이 실행 중이거나 종료 직후 유예 시간 중이면 새 읽기를 시작하지 않고, 이미 시작한 읽기는 취소 토큰으로 중단합니다. 부팅 직후에는 디스크 작업을 잠시 보류합니다. |
| 게임 시작·종료 규칙 | `GameDispatcher.Stage.cs`, `StageStreamRule.cs`, `StageStreamPlans.cs`, `PrefetchStreamer.Stage.cs`, `QueuedStarts.cs`, `QuickExitGuard.cs`, `QuickExitRule.cs`, `PlayRecorder.cs`, `PlayPeriods.cs`, `Core/Trace/TraceStages.cs`, `Windows/KernelDrivers.cs` | 단계 색인(추적 기록과 같은 폴더에 만들지만 읽는 곳이 없음. 옛 단계 스트림은 삭제했습니다), 실행 직후 종료 감지(짧은 세션을 세고, 정상 세션이 나와 연속 횟수가 초기화될 때까지 부가 작업을 한 번 건너뛰며, 새로 로드된 커널 드라이버를 알림. 상태는 `quick_exit.json`), 실행 파일별·10분 단위 요약이 있는 플레이 기록입니다. |
| 캐시 유지(SOLAR) | `Solar.cs`, `SolarPolicy.cs`, `Rewarm.Ladder.cs`, `StreamRequeue.cs`, `Prewarm.Solar.cs`, `Prewarm.PlayTouch.cs`, `Prewarm.PlayHold.cs`, `PlayRanking.cs`, `WarmEstimateCache.cs`, `Windows/StandbyTouch.cs`, `Windows/CacheProbe.cs`, `Windows/FileGuards.cs` | 이전 C# 예열기 경로의 코드입니다. 설치 서비스는 예열기를 만들지 않으므로 실행되지 않습니다. 게임이 실행되는 동안의 매핑 유지와 스파스 블록 유지(`memory.keep_hold`, `memory.keep_sparse`), 예열 직후 범위를 읽은 순서의 역순으로 캐시에서 한 번 더 읽어, 같은 우선순위의 대기 목록에서 밀려나는 순서를 정하던 역순 다시 읽기(`Rewarm.Ladder.cs`)와, 우선순위가 가장 높은 게임에 같은 읽기를 한 번 더 하던 일은 삭제했습니다. `PlayRanking.cs` 는 유지 목록의 앞 2 GiB 를 경기 중에 읽힌 블록에 가중치를 둔 점수 순으로 배치하고, `WarmEstimateCache.cs` 는 예산 계산이 쓰는 게임별 크기 추정값을 최대 10분 보관합니다. [SOLAR](SOLAR.ko.md)를 보십시오. |
| 배경 프로그램 우선순위 낮추기(시작 복구만 남음) | `BackgroundYield.cs`, `BackgroundYield.Select.cs`, `BackgroundYield.State.cs`, `BackgroundYield.Restore.cs` | 대상 선택, 작업 집합 비우기, 우선순위 낮추기, 빠른 경로, 쓰는 중인 프로그램 처리는 삭제했습니다. 남은 것은 서비스 시작 때 이전 버전이 `background_yield.json` 에 남긴 낮춘 우선순위를 프로세스 번호와 생성 시각이 맞을 때만 되돌리는 복원입니다. 우선순위를 설정하는 함수는 마지막 Win32 오류와 NTSTATUS 를 돌려주며, 접근 거부 건수는 따로 셉니다. [자동 모드](AUTO_MODE.ko.md#배경-프로그램-우선순위-낮추기)를 보십시오. |
| 안티치트 판정 | `Core/Discovery/AntiCheat.cs`, `Capabilities.cs` | 설치 폴더의 파일·폴더 이름만 보고 안티치트 종류를 짐작합니다(파일을 열지 않음). 기능별 정책표가 추적·고정·SSD 보조 저장의 허용 여부를 정합니다. 서비스(`AutoTracer`, `PinKeeper`, `AutoTier`)와 명령행(`Commands/AntiCheatGuard.cs`)이 같은 규칙을 씁니다. 탐지에 실패하면(`unknown`) 금지 쪽으로 봅니다. 종류별 정책은 [ANTICHEAT.ko.md](ANTICHEAT.ko.md)에 있습니다. |
| SSD 보조 저장 | `AutoTier.cs`, `Core/Tier/` | 선택 기능입니다. 로딩 중 읽은 파일의 사본을 SSD 에 두고 원래 자리에 심볼릭 링크를 둡니다. 저널은 `tier\<게임>.json` 입니다. |

## 자료 흐름

현재 흐름은 발견 → 추적·학습 → `ResidentPlanExporter` → `resident_plan.json` → `AsterCacheResident` 순서입니다. 각 단계의 산출물은 데이터 폴더에 파일로 남고, 다음 단계가 그 파일을 읽습니다. 아래 그림과 3~5번 단계의 계획·재배치·예열은 이전 C# 실행 경로이며 이 빌드의 설치 서비스는 실행하지 않습니다.

```mermaid
flowchart LR
    R["발견<br/>AutoRegistry"] --> T["기록<br/>AutoTracer"] --> L["계획·재배치<br/>AutoRelocator"] --> P["예열<br/>Prewarmer"]
    R -.-> F0["config.json"]
    T -.-> F1["plans: 게임.trace.json"]
    L -.-> F2["plans: 게임.plan.json<br/>journals: 게임.jsonl"]
    P -.-> F3["prewarm_status.json"]
```

1. **발견.** `AutoRegistry` 가 게임을 `config.json` 의 `games[]` 에 `source: auto` 로 등록합니다.
2. **기록.** 등록 게임이 처음 실행되면 `AutoTracer` 가 `Tracer` 의 실시간 ETW 세션으로 읽기를 기록해 `plans\<게임>.trace.json` 에 씁니다. 이후 플레이는 `.trace.runN.json` 으로 모아 합칩니다. 자동 추적은 디스크 읽기 완료를 요청별로 더하고(`IoSummaryCollector`), 게임이 끝난 뒤 파일 배치로 (파일, 블록) 행으로 바꿔(`IoLayoutScan` 이 배치를 조회하고 `IoBlockMapper` 가 대응) 각 회차 추적 기록 옆에 두는 파일 `.trace.runN.json.io.json` 에 씁니다. 개별 디스크 읽기 완료도 같은 배치 조회에서 파일 오프셋을 찾아 `.trace.runN.json.reads.bin` 에 씁니다.
3. **계획.** `AutoRelocator` 가 추적 기록에서 로딩 중 읽은 블록 목록(`HotSet`, 로딩 때 읽힌 블록 전체)을 뽑습니다. `PlanFile` 은 `ZoneAllocator` 가 고른 재배치 영역을 사용해 배치 계획 `plans\<게임>.plan.json` 과 읽기 순서 파일 `.plan.json.prefetch.json` 을 씁니다. 수동 `aster plan` 과 같은 코드입니다.
4. **재배치.** 게임이 꺼져 있고 PC 가 유휴 상태이면 수동 재배치와 같은 `Applier` 가 `NtfsVolume` 의 `FSCTL_MOVE_FILE` 로 조각을 옮깁니다. 이동마다 `journals\<게임>.jsonl` 에 기록하고, 검증이 실패하면 `Reverter` 가 저널대로 되돌립니다.
5. **예열.** `Prewarmer` 가 `ZoneStreamer` 로 재배치 영역의 파일을 읽기 전용으로 매핑해 `PrefetchVirtualMemory` 로 요청하고, 결과를 `prewarm_status.json` 에 씁니다. 스파스 속성 파일은 매핑하지 않고 목록 순서대로 파일 캐시를 거치는 버퍼드 읽기로 읽습니다. 한 PC(HDD)의 테스트 파일에서 스파스 파일은 매핑을 만들면 캐시된 페이지가 버려졌고 버퍼드 읽기만 쓰면 버려지지 않았기 때문입니다([SOLAR](SOLAR.ko.md)). ORBIT 이 켜져 있으면 읽기 전에 예열 순서가 바뀝니다.

## 데이터 폴더

`%ProgramData%\AsterCache` 의 파일입니다. 서비스는 SYSTEM, 설정 편집과 되돌리기는 관리자만 쓸 수 있습니다.

| 파일 | 쓰는 쪽 | 내용 |
|---|---|---|
| `config.json` | 관리 창·서비스 | 설정과 게임 목록입니다. 쓸 때는 `config.json.lock` 으로 잠그고, 서비스가 5초마다 다시 읽습니다. |
| `plans\<게임>.trace.json`, `.trace.runN.json`, `.trace.common.json` | 서비스·`aster trace` | 읽기 기록, 플레이별 기록, 모든 플레이에서 반복된 구간입니다. 프리페치·공유 프로필에서 만든 기록은 `.boot.trace.json` 입니다. |
| `plans\<게임>.trace.runN.json.reads.bin` | 서비스 | 추적한 플레이에서 게임 디스크의 읽기 완료마다 한 행입니다. 회차를 저장한 뒤 낮은 I/O 우선순위로, 등록 게임이 실행 중이 아닐 때만 씁니다. `plans` 의 회차별 읽기 기록은 형식 버전 1 이고, `play_series` 의 진단 기록은 학습 정보를 담을 수 있으면 버전 3 으로 저장합니다. 리틀엔디언이며 읽는 쪽은 버전 1~3 을 받고, 경기 중 로딩 구간의 읽기 범위 학습에는 버전 2·3 을 씁니다(버전 1 은 학습에 쓰지 않습니다). 버전 2 는 행 뒤에 ETW 세션이 잃은 이벤트 수와 파일마다의 ID·크기·수정 시각을, 버전 3 은 파일마다의 ChangeTime 도 저장합니다. `ACRREAD1`, 형식 버전과 헤더 크기 `uint32`, ASCII 16진 세션 ID 32바이트, 플레이 세션 시작 UTC .NET 틱 `int64`, 그 시작 기준 관찰 시작·끝 µs `int64`(UTC 시계로 잰 참고값), 누락 수·잘린 행 수 `uint64`, 파일·레코드 수 `uint32` 순의 96바이트 헤더 뒤에 허용 루트 안 UTF-8 경로(각각 `uint32` 바이트 길이), 40바이트 행(완료 µs `int64`, 오프셋 `int64`, 요청 순번·디스크 번호·파일 번호·길이·지연 µs·플래그 `uint32` 여섯 개)이 옵니다. 완료 시각은 `play_series` 의 `t_s` 와 같은 플레이 세션(PlayRecorder 세션 시작)을 원점으로 한 부호 있는 µs 입니다(런처가 먼저 실행돼도 맞음). 원점보다 앞선 완료는 음수입니다. 파일 번호 0이면 오프셋은 디스크 위치입니다(허용 파일로 풀지 못했거나, 플레이 중 바뀐 파일로 표시돼 끝난 뒤 배치를 믿을 수 없는 경우). 1부터는 경로 표 순서의 파일 번호이고 오프셋은 파일 위치입니다. 여러 파일 구간에 걸친 요청은 같은 요청 순번으로 나뉘어 적히고 길이·지연의 합이 원래와 같습니다. 요청 순번은 이 파일에 보관된 완료의 처리 순서입니다. 플래그는 추적 라이브러리가 넘겨 주는 값에 서비스가 표시를 더한 것으로 I/O 우선순위 비트가 이미 빠져 있습니다: 비트 0~28은 `IRP_NOCACHE` 0x01·`IRP_PAGING_IO` 0x02 등, 비트 29는 서비스 자체 읽기와 겹친 행, 30~31은 프로세스 귀속(모름/게임 트리/그 밖 = 0/1/2)입니다. 길이는 부호 없는 값으로 읽고(0x80000000 이상 포함), 걸린 시간은 `uint32` 최댓값을 넘으면 그 최댓값으로 기록합니다. 헤더의 누락 수는 수집하지 못한 완료(버퍼 16 MiB 상한, 또는 이미 두 플레이가 버퍼를 차지해 예산이 없는 경우, 서비스 전체 합 32 MiB)이고, ETW 세션 자체가 잃은 이벤트는 들어 있지 않습니다. 잘린 행 수는 파일 20 MiB 상한 때문에 생략된 행이며, 요청은 한 건 전체를 적거나 아예 적지 않습니다. 게임별 최근 8개 회차 파일을 보관합니다. 사용자 지정 데이터 폴더가 게임과 같은 물리 디스크이면 쓰지 않습니다. 한계: 회차로 저장되지 않은 플레이(논리 읽기가 너무 적음)는 기록이 없고, 파일 배치 조회를 미룬 플레이는 조회가 끝났을 때 쓰며 끝내 끝나지 않으면 디스크 오프셋만으로 씁니다. 회차 번호가 다시 매겨지면 헤더의 세션 ID 와 플레이 시작 시각으로 로그와 회차의 짝을 확인합니다. `plans` 의 회차별 기록은 계획 입력이 아니며, 원시 추적 기록이 없는 플레이의 경기 중 로딩 구간 범위는 `play_series` 의 진단 기록에서 학습합니다. 지워도 안전합니다. |
| `plans\<게임>.trace.runN.json.io.json`, `plans\<게임>.trace.json.io-only.NN.json`, `plans\<게임>.trace.json.io.tried` | 서비스 | 버전 4 디스크 읽기·파일 읽기 방식 집계입니다. `read_modes` 각 행은 `path`, `cache_requests`, `cache_bytes`, `nocache_requests`, `nocache_bytes`, `paging_requests`, `paging_bytes`(알면 `open_options` 도: 대상 프로세스가 파일을 열 때 준 순차·캐시 없음·임의 접근 옵션의 합)를 담습니다. `quality` 에는 `read_modes_files_dropped`, `read_modes_reads_unnamed`, 표시 값 최대 32개의 `read_modes_flag_counts`(`flags`, `reads`), `read_modes_flag_count_other`, `read_modes_observed_until_utc` 가 추가됩니다. `read_modes_dropped_requests` 는 버린 경로 목록 상한을 넘어 경로를 보관하지 못한 요청 수이고, `read_modes_files_dropped_exact` 는 버린 파일 수가 정확한지 표시합니다. 버전 3 은 읽을 수 있으며, 이 경우 읽기 방식은 알 수 없는 값으로 처리합니다. `files` 행에는 `file_ref`·`size`·`mtime_ticks`·`change_time_ticks`(추적 당시의 파일 ID·크기·수정 시각·ChangeTime)가 있을 수 있고, 없는 옛 파일도 읽습니다. 세션 ID 로 서로 다른 플레이를 구분하고, 측정 전용 요약은 최대 32개까지 둡니다. 측정 자료이며 지워도 안전합니다. 학습은 이 파일 행의 속성을 현재 파일과 대조해, 저장된 파일 ID 나 ChangeTime 을 지금 읽지 못하면 그 범위를 제외합니다. |
| `plans\<게임>.plan.json`, `.plan.json.prefetch.json`, `.warmonly.json` | 서비스·`aster plan` | 배치 계획, 예열 입력, 예열 전용 목록입니다. |
| `plans\<게임>.orbit.json` | 서비스·`aster orbit` | ORBIT 의 로딩 시나리오 모형입니다. |
| `journals\<게임>.jsonl` | `Applier` | 재배치 저널입니다. 이전 저널은 `.jsonl.<UTC 시각>` 으로 보관합니다. |
| `tier\<게임>.json` | 서비스 | SSD 보조 저장 저널입니다. |
| `auto_status.json` | 서비스 | 게임별 자동 단계(`discovered`, `tracing`, `learning`, `waiting_idle`, `relocating`, `done`, `failed`, `skipped`), 재배치 기록, 플레이 기록, 예열 적중률입니다. |
| `prewarm_status.json` | 서비스 | 게임별 마지막 예열 결과입니다. |
| `play_samples.json` | 서비스 | 게임별 최근 50회 플레이 구간의 디스크 읽기량·지연과 시작 예열·스트림 상태입니다. 플레이에서 뒤에 실행된 실행 파일마다의 스트림 결과와 +30·+60·+120초 구간(`stageStarts`), 10분 단위 요약(`periods`)도 담습니다. |
| `play_series\<게임 키>_<시작 시각>.csv` 와 `.lists.csv` | 서비스 | 플레이의 매초 한 줄(프레임 값, CPU·메모리·그래픽 메모리·디스크 값, 게임의 읽기 바이트와 작업 집합, 로딩 판정(게임이 로딩 중인지), 서비스가 하던 일)과 30초마다의 우선순위별 대기 목록 크기입니다. 게임별 최근 8개 플레이만 보관합니다. 프레임 간격을 재는 동안(안티치트 게이트가 프레임 측정을 막은 게임은 프레임 열과 그래픽 열을 비운 채) `play.series` 가 `true` 일 때만 쓰며, 열은 [자동 모드](AUTO_MODE.ko.md)에 있습니다. |
| `play_series\<게임 키>_<시작 시각>.longframes.csv` | 서비스 | 100 ms 이상인 프레임마다 한 줄: 그 구간에 걸쳐 있던 게임 프로세스의 디스크 요청 수와 바이트, 가장 오래 걸린 읽기·쓰기의 시각과 크기, 직전 1초의 쓰기, 로딩 판정, 확인을 마쳤는지(`obs`). 프레임이 끝나고 10초 뒤에(또는 플레이가 끝날 때) 대조해 플레이가 끝날 때 한 번 쓰고 게임별 최근 8개만 보관합니다. 디스크 요청을 받는 자동 추적 세션과 프레임 세션이 모두 있던 플레이에만 있으며, 열은 [자동 모드](AUTO_MODE.ko.md)에 있습니다. |
| `play_series\<게임 키>_<시작 시각>.reads.bin`, `.fileio.bin`, `.frames.bin`, `.diskio.csv` | 서비스 | 플레이 전체의 진단 기록입니다. `.reads.bin` 은 읽기별 위치·크기·요청과 완료 시각(형식 버전 4), `.fileio.bin` 은 파일을 연 방식과 읽기 요청·완료·닫은 시각(`auto.record_file_events`), `.frames.bin` 은 프레임 하나하나의 간격(64 MiB 상한), `.diskio.csv` 는 게임 디스크의 초 단위 쓰기·읽기 완료 요약입니다. 임시 원본과 변환본은 각각 256 MiB 까지이며 게임별로 최근 8회, 합계 2 GiB 까지만 보관합니다. 기록 내용과 이용 약관 주의는 [안티치트 호환](ANTICHEAT.ko.md#기록-내용과-이용-약관-주의)에 있습니다. |
| `quick_exit.json` | 서비스 | 게임별 연속 짧은 종료 횟수와 실행 길이, 짧은 종료가 연속으로 발생했을 때 부가 작업을 건너뛴 결과, 마지막 정상 실행 때 조회한 커널 드라이버 목록입니다. 지워도 안전합니다(횟수가 다시 시작합니다). |
| `plans\<게임>.trace.json.stages.json`, `.stages.tried` | 서비스 | 병합한 추적 기록과 같은 폴더에 만든 단계 색인과, 그것을 만들려고 추가로 추적해 본 횟수입니다. 지워도 안전합니다. |
| `orbit_mode.json`, `disk_model.json`, `benchmark_samples.json` | 서비스 | ORBIT 모드, 디스크별 보정 표본, 로딩 시간 표본입니다. |
| `resident_plan.json` | 서비스 | 상주 서비스의 계획 파일입니다. 게임마다 실행 파일 이름, 기능별 허락, 첫 로딩 범위 목록(파일과 물리 위치 순서의 범위)을 담습니다. 형식 버전 3 이며 범위 목록마다 출처(`source`)가 있습니다. 게임 중 캐시 유지가 가장 먼저 지킬 되풀이 읽기 범위는 선택 항목 `set.repeat_only`(자체 파일 표와 [파일 번호, 오프셋, 길이, 등급] 행, 최대 16,384개·1 GiB, 범위 16,384개일 때 계획 파일이 약 1.4 MiB 로 계산되어 시작 때 재확인 한도 4 MiB 안)에 담고, 잘못되면 그 항목만 버립니다. `load_phases` 는 추적으로 배운 구간별 범위 목록이고, `prior_ranges` 는 구간별 범위 목록이 없는 게임에서 옛 예열 범위 목록으로 만든 범위 목록입니다. 게임이 실행 중이 아닐 때의 읽기 허락(`idle_warm`)은 추적 허락과 별개로, 게임 파일을 읽어도 되는지의 판정과 게임별 예열 설정으로 정하고, 허락 `start_touch` 와 `hold` 는 매핑 유지와 게임 시작 시 접근을 없애기 전에 쓰였고, 상주 서비스는 지금 이 둘을 읽되 쓰지 않습니다(게임 중 다시 읽기는 `idle_warm` 을 따릅니다). 최상위 `limits` 의 `hold_floor_mib` 는 가용 메모리가 이 값 아래이면 새 예열을 하지 않는 하한이고, 파일마다 `hold`(지금은 상주 서비스가 쓰지 않음), 범위마다 등급 0~7 이 있습니다. 출처와 무관하게 실행 이미지(`MZ`), 안티치트 구성요소 파일, 압축 파일, 게임이 쓰는 파일(가변으로 표시되었거나 가변 파일 이름 규칙에 걸린 파일)은 범위 목록에서 제외되고(아래 `set.idle_only` 는 예외), 게임의 허용 루트 밖이나 다른 볼륨의 파일도 빠집니다. `load_phases` 범위 목록은 여기에 더해 크기·수정 시각·저장된 파일 ID 가 범위 목록 파일과 다르거나 순위 목록을 만든 뒤 바뀐 파일을 뺍니다. 스파스 파일, `ViewHold.MinFileBytes`(16 MiB) 미만 파일, 게임이 파일 캐시를 거치지 않고 읽는 파일, 매핑 유지 규칙을 만들 수 없는(원시 추적 없음) 게임의 파일은 빼지 않고 `hold: false` 로 넣습니다(매핑 유지 규칙을 읽다가 입출력 오류가 난 파일만 `ResidentPlanExporter.cs` 가 `hold rules unavailable` 로 뺍니다). `prior_ranges` 범위 목록은 스파스 파일도 빼며 모든 파일이 `hold: false` 입니다. 필드 목록은 `rust/resident/src/plan.rs` 를 보십시오. 버전 3 은 선택 필드 `set.match_ranges`(`[파일 번호, 오프셋, 길이, 등급]`)도 받습니다. 기록 전용 서비스가 원시 읽기 기록(원시 기록이 없는 플레이는 디스크 읽기 기록 `.reads.bin`)에서 첫 긴 로딩이 끝난 뒤 300초 동안 서로 다른 두 플레이 이상에서 파일 캐시를 거쳐 읽힌 블록을 최대 512 MiB 골라 쓰며(첫 로딩 범위와 겹치는 바이트는 뺌), 이것만 쓰는 파일은 `files[]` 끝에 `hold: false` 로 더합니다. `set.bytes` 는 여전히 `ranges` 의 합입니다. 읽는 쪽은 `match_ranges` 가 잘못되면(겹침, 파일 끝을 넘는 범위, 같은 파일이 두 번호로 실림 등) 그 필드만 버리고 로그를 남깁니다. 계획 파일의 크기·항목 수·바이트 상한에 닿으면 `match_ranges` 를 먼저 줄이고 게임의 범위 목록 전체는 지우지 않습니다. 정규화한 `match_ranges` 는 계획 파일이 새로 쓰인 뒤(세대가 바뀐 뒤) 범위 목록이 그대로인지 가리는 지문에 들어갑니다. 게임이 실행 중이 아닐 때 상주 서비스는 이것을 `ranges` 다음에 파일 캐시로 읽습니다. 형식 버전 3 은 선택 항목 `set.idle_only` 도 받습니다. 이 항목은 게임이 제자리에서 고쳐 쓰는 파일을 위한 것입니다. `files`, `ranges`, `match_ranges` 에는 게임이 다시 쓰는 파일을 넣지 않으므로, 이런 파일의 일부 범위는 게임이 실행 중이 아닐 때만 예열하도록 `set.idle_only` 에 따로 기록합니다. 이 항목은 범위 목록의 `files` 와 같은 모양에 선택 필드 `change_time_filetime` 이 더해진 자기만의 `files[]` 와, 각각 `[0부터 세는 파일 번호, 오프셋, 길이]` 인 `ranges` 를 가집니다(오프셋은 4 KiB 의 배수이고 범위는 파일 길이 안이어야 합니다). 이 항목이 없으면 이전과 같이 읽으며, 이 항목을 모르는 이전 상주 서비스는 무시합니다. 항목의 형식이 틀리거나, 항목의 파일이 범위 목록의 파일과 파일 ID 나 정규화한 경로가 같거나 두 번 적혔거나, 범위가 겹치면 읽는 쪽은 항목 전체를 버리고 나머지 범위 목록은 그대로 두며 이유를 로그에 남깁니다(`<게임>: invalid idle_only ignored (...)`, 계획 파일 세대와 게임마다 한 번). 범위 목록 전체의 바이트 상한이나 범위 수 상한 16,384 개를 처음 넘게 하는 범위부터 그 뒤의 범위를 모두 버립니다(`<게임>: idle_only tail dropped: ...`, 같은 방식으로 기록). 기록 서비스는 `memory.idle_lift_written_files` 가 켜져 있는 동안에만 이 항목을 만듭니다. 블록이 후보가 되려면 최근 8번의 기록된 플레이 중 2번 이상에서 첫 로딩 구간에 읽혔어야 하고, 그때마다 지금과 같은 파일 ID 의 파일이며 그 플레이에서 게임의 쓰기가 관측됐어야 합니다. 그 파일에는 파일 캐시를 거치지 않는 읽기가 없고 캐시를 거친 읽기나 페이징 읽기가 하나 이상 있어야 합니다(게임이 매핑해서 읽는 캐시 파일은 기록에 페이징 읽기로 잡히며, 캐시 없는 읽기가 섞인 파일은 전부 뺍니다). 후보는 플레이 수, 그다음 읽기 지연 합 순으로 고르며, 첫 로딩 범위와 경기 중 로딩 구간 범위를 채우고 범위 목록 전체 상한에서 남는 양 안에서 최대 1,024 MiB 입니다. 파일 배치를 조회할 수 없는 파일, 허용 경로 밖의 파일, 안티치트 프로세스 파일, 범위 목록을 만든 뒤 바뀐 파일, 파일 캐시 없이 읽히는 파일, 임시 파일을 이름 바꿔 덮어쓰는 파일, 브라우저 캐시·설정·로그·세이브, 압축·스파스 파일, 이미 범위 목록에 있는 파일은 뺍니다. 파일의 데이터는 읽지 않고 속성만 조회하며, 등록 게임이 실행 중이면 이 항목을 만들지 않습니다. 계획 파일이 64 MiB 를 넘으면 마지막 플레이가 가장 오래된 게임부터 `idle_only` 를 먼저 빼고, 그래도 넘으면 `match_ranges` 를 줄이며 필요하면 범위 목록을 비웁니다. 상주 서비스는 게임이 실행된 순간과 플레이 중에도 계획 파일을 4 MiB 한도 안에서 다시 읽어 확인하는데, 4 MiB 이하의 계획 파일이 이 항목 때문에 그 한도를 넘게 되면 `idle_only` 의 뒤쪽 범위를 덜어 냅니다. 서비스 시작, 게임 종료 뒤 학습, 설정 다시 읽기 때 새로 만들고 10분마다 다시 기록하며, 원자적으로 교체합니다. |
| `resident\state.json`, `resident\resident.log`, `resident\plays.jsonl`, `resident
eread_rounds.jsonl` (게임 중 다시 읽기의 회차별 진단 파일, 줄을 메모리에 모았다가 30초마다, 한도 대기에 들어갈 때, 플레이가 끝날 때 씀; 회차 줄에는 후보에서 뺀 확인 기록 없는 바이트, 고른 범위 가운데 확인 뒤 재사용량이 0·0 초과·목록 크기 이상인 바이트, 재사용량 0 범위에서 느린 완료로 건너뛴 횟수와 청구 시간, 한 바퀴의 대상 바이트와 처리한 바이트, 보호 장치(문턱을 거치지 않은 회차의 요청 바이트 합이 대상 크기의 2배를 넘을 때)가 한 바퀴를 끝낸 횟수가 있고, 플레이 기록에는 같은 합계가 `reread_` 로 시작하는 선택 필드로 붙습니다) | 상주 서비스 | 상주 서비스의 상태, 로그, 플레이별 기록입니다. 쓰는 쪽은 상주 서비스 하나입니다. `resident.log` 는 크기 상한에 도달하면 기존 로그를 교체합니다. |
| `tray.json` | 트레이 | 트레이 전용 설정(`notifications.enabled`)입니다. 예전 `update_feed_url` 키는 무시합니다. 업데이트 방식은 `config.json` 의 `update.mode`·`update.prerelease` 입니다. |
| `logs\service.log`, `logs\tray.log` | 서비스, 트레이 | 로그입니다. 트레이가 데이터 폴더에 쓸 수 없으면 `%LocalAppData%\AsterCache\logs` 에 씁니다. |

## 트레이 앱과 서비스의 통신

서비스에 명령을 보내는 통로는 없습니다. 트레이는 파일과 Windows 서비스 관리자(SCM)만 씁니다.

- **설정.** 관리 창이 `ConfigEditor` 로 `config.json` 을 고치면 서비스가 5초 안에 다시 읽습니다.
- **상태.** `auto_status.json` 은 C# 서비스의 상태 파일이고 `prewarm_status.json` 은 이전 C# 예열의 상태 파일입니다. 현재 상주 서비스는 `resident\state.json`, `resident\resident.log`, `resident\plays.jsonl` 에 상태와 기록을 남깁니다. 트레이는 5초마다 상태 파일을 읽어 아이콘·툴팁·메뉴·상태 탭을 갱신합니다. 예열 기록과 게임별 배치 판정은 관리 창이 `aster.exe status` 를 자식 프로세스로 실행해 한 줄 JSON 으로 받습니다.
- **작업.** 추적 기록 수집, 계획, 재배치, 되돌리기는 관리 창이 `aster.exe` 를 실행합니다. 관리자 권한이 필요하면 UAC 로 승격하고 결과는 `--result-file` 로 받습니다.
- **서비스 제어.** 상태 조회는 SCM 으로 비관리자도 됩니다. 트레이의 서비스 제어는 `sc.exe` 로 `AsterCache` 를 제어합니다. 두 서비스의 등록과 제거는 설치 프로그램에서 수행합니다.
- **지금 예열.** 트레이 프로세스가 같은 `PrefetchStreamer` 로 직접 읽습니다.
- **갱신.** 트레이가 정해진 저장소의 GitHub 릴리스를 확인하고, 설치본을 관리자 권한으로 실행 중이면 검증한 설치 파일을 조용히 실행합니다(`Update/AutoUpdater.cs`). 그 밖에는 새 버전만 알립니다. 서비스는 업데이트를 내려받지 않습니다. 공유 프로필 내려받기(`ProfileFeed.cs`)는 이전 C# 서비스 기능이며 기록 전용 경로에서는 실행하지 않습니다. 트레이와 서비스 버전이 다르면 트레이가 알립니다.

## 안전 장치

코드가 데이터를 지키는 방법입니다. 게임을 쓰는 방법과 주의사항은 [GAME_GUIDE.ko.md](GAME_GUIDE.ko.md)를 보십시오.

- **내용 검증.** 재배치 전후 SHA-256 을 비교합니다. 내용이 다르면 실패로 기록합니다.
- **저널과 되돌리기.** 이동한 조각마다 저널(JSON Lines)을 남기며, `revert` 로 예전 물리 배치로 되돌립니다. 데이터 내용은 바뀌지 않습니다. 이전 저널은 지우지 않고 `<게임>.jsonl.<UTC 시각>` 이름으로 보관합니다.
- **허용 폴더와 볼륨 고정.** `allowed_roots` 밖의 파일과 `volume_label` 이 다른 볼륨은 건드리지 않습니다.
- **중단 처리.** 재배치 중 게임이 시작되면 이동 중이던 한 조각만 끝내고 멈춥니다. 저널에 재개 지점을 남기고, 게임이 끝난 뒤 같은 계획으로 이어갑니다.
- **여러 날에 나눠 옮기기.** 여러 날에 걸쳐 옮기는 중에 남은 재배치 영역을 다른 파일이 차지하거나 계획이 바뀌어도, 이미 옮긴 부분은 다시 옮기지 않고 남은 부분만 새 빈 구간에 다시 계획합니다. 같은 디스크의 여러 게임이 같은 빈 구간을 잡지 않습니다.
- **데이터 폴더 권한.** `%ProgramData%\AsterCache` 는 SYSTEM 과 Administrators 만 쓸 수 있고, 일반 사용자는 읽기만 합니다. 서비스를 제거해도 데이터 폴더는 남으며, `cs_service.ps1 -Action uninstall -PurgeData` 를 명시했을 때만 지웁니다.
- **권한 확인.** 관리자 권한이 없으면 재배치와 되돌리기는 아무것도 바꾸지 않고 `not_admin` 으로 끝납니다.

## 저장소 구성

- `csharp/` — C# 구현. 명령행 도구 `aster`, 서비스, 관리 창, 설치 프로그램 스크립트, 테스트
- `kernel/` — 커널 미니필터 AsterFlt 소스. 실험용이며 적재하지 않습니다.
- `prefetch/`, `relayout/`, `bench/` — 각각 Python 으로 구현한 선읽기(기록된 블록을 순서대로 미리 읽음), 재배치, 측정 도구입니다. C# 구현의 결과를 교차 검증할 때 기준으로 씁니다. [PYTHON_TOOLS.ko.md](PYTHON_TOOLS.ko.md)를 보십시오.
- `scripts/` — 참조 구현의 실험용 관리자 PowerShell 스크립트
- `docs/` — 사용자 안내, 설계·연구 기록, 측정 결과 요약
- `tests/` — Python 참조 구현의 단위·회귀 테스트
- `results/` — 측정 결과 JSON 과 로그
- `.github/workflows/` — C# 빌드와 테스트, 커널 빌드 워크플로
- 루트의 `*.py` — 이전 버전과 SQLite 캐시 참조 구현, 테스트·측정 스크립트
- `VALIDATION_REPORT.md` — 검증 보고서
