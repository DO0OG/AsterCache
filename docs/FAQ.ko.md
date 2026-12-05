[English](FAQ.md) | **한국어**

# 자주 묻는 질문과 문제 해결

> 짧게 답하고, 자세한 설명은 해당 문서로 안내합니다. 먼저 README 의 [시작하기](../README.ko.md#시작하기)를 보십시오.

> 이 빌드의 설치 서비스는 기록 전용입니다. 예열·재배치·배경 양보·SOLAR·시작 스트림·`service.log` 의 예열 줄에 관한 답은 이전 C# 서비스의 동작을 설명하며, 현재 상주 서비스의 읽기 중단 사유와 플레이별 매핑 기록은 `resident\resident.log` 와 `resident\plays.jsonl` 에서 확인합니다.

## 자주 묻는 질문

**SSD 에 설치한 게임도 되나요?**
아니요. HDD 에 있는 게임만 대상입니다. SSD 에 있는 게임은 필요가 없으므로 건너뜁니다. Windows 가 설치된 HDD 에 있는 게임은 발견과 예열만 하고(상태 "prewarm only (system drive)") 재배치하지 않습니다.

**하드디스크 수명에 나쁜가요?**
재배치는 게임 드라이브에 쓰지만 상한이 있습니다. 한 번에 SMR 드라이브는 최대 1 GiB(그 밖에는 2 GiB), 하루에 SMR 은 2 GiB(그 밖에는 8 GiB)이고, PC 가 한가할 때만 합니다. 그 뒤에는 주로 읽으며, 자동으로 하는 배경 읽기에는 드라이브마다 하루 상한이 있습니다(`auto.idle_read_gib_per_day`, [설정](CONFIGURATION.ko.md)). 드라이브 수명, 온도, 소음에 미치는 영향은 측정하지 않았습니다. [하드디스크에 미치는 영향과 주의사항](../README.ko.md#하드디스크에-미치는-영향과-주의사항)과 [게임 적용 안내](GAME_GUIDE.ko.md)를 보십시오.

**게임을 하는 동안 무엇을 하나요?**
게임이 시작되면 상주 서비스가 허용된 파일 범위를 읽기 전용 매핑으로 접근합니다(이전 C# 서비스의 시작 스트림은 기록된 데이터를 최대 120초 동안 순서대로 읽었고 로딩 경계에서 더 일찍 멈췄습니다). 같은 디스크의 배경 작업(재배치, 예열, 다른 읽기)은 기다리거나 멈춥니다. 플레이 기록을 위해 게임 파일이나 프로세스가 아니라 디스크의 읽기 카운터를 표본으로 읽습니다. 프레임 측정 게이트가 ETW 세션을 막는 게임도 매초 기록은 남기되, 프레임 열과 그래픽 열은 비우고 시스템 전체 값(프로세스 목록, 메모리 목록, CPU 시간, 디스크 카운터)만 담으며 게임 프로세스를 열지 않고 그래픽 카운터도 읽지 않습니다([안티치트](ANTICHEAT.ko.md)). 트레이스가 허용된 게임에서는 기록 세션이 플레이 내내 열려 있지만, 읽기는 기록 창(게임 시작부터 정해진 시간 동안과, 그 뒤 일정 간격으로 여는 짧은 추가 구간) 안에서만 저장합니다. 게임이 이어서 등록된 다른 실행 파일을 띄우면(예를 들어 런처 뒤에 뜨는 게임 본체) 그 프로그램이 처음 읽는 블록을 뜬 직후 낮은 I/O 우선순위로 읽습니다(단계 스트림). 게임과 무관한 프로그램도 그 세션 동안 메모리를 양보합니다([배경 메모리 양보](AUTO_MODE.ko.md#배경-메모리-양보)). 단계는 [자동 모드](AUTO_MODE.ko.md), 설정은 [설정](CONFIGURATION.ko.md)에 있습니다.

**지우면 어떻게 되나요? 게임을 목록에서 빼면요?**
프로그램을 제거하면 먼저 SSD 보조 저장의 링크를 되돌린 뒤 프로그램과 서비스를 지웁니다. 데이터 폴더 `%ProgramData%\AsterCache` 는 남습니다. 이미 옮긴 조각은 되돌려지지 않으며 어느 쪽이든 파일 내용은 그대로입니다. 예전 배치로 복원하려면 먼저 게임 탭에서 **되돌리기**를 누르십시오. 게임을 목록에서 빼도 파일은 그대로입니다. [사용법](USAGE.ko.md#자주-하는-작업)을 보십시오.

**RAM 을 얼마나 쓰나요?**
예열한 데이터는 일반 파일 캐시입니다. 상주 서비스의 첫 로딩 범위 상한은 4,096 MiB 이며 그중 매핑 유지 대상은 최대 2,560 MiB 입니다. 실제 유지량과 해제 시점은 가용 메모리와 플레이 조건에 따릅니다. 이전 C# 예열은 모든 게임을 합쳐 기본으로 물리 RAM 의 절반 이하(`prewarm.max_cache_mib`)였고 예열 뒤에도 가용 RAM 이 4 GiB 이상 남을 때만 실행했습니다. 다른 프로그램이 메모리를 필요로 하면 Windows 가 캐시를 회수합니다. 가용 메모리에 예열 목록 전체가 들어가지 않으면 들어가는 앞쪽 부분만 읽되 4 GiB 예비량보다 256 MiB 를 더 비워 두고, 나머지는 메모리가 다시 날 때 읽습니다. 예비량과 캐시 예산을 낮추지는 않습니다. [설정](CONFIGURATION.ko.md)을 보십시오. 트레이는 로그 전체를 읽지 않고, 서비스는 등록 해제된 게임의 남은 데이터를 정리합니다. 이것이 메모리 사용에 주는 영향은 재지 않았습니다.

**게임을 켠 뒤 열어 두었던 프로그램이 잠깐 느려졌습니다. 왜 그런가요?**
이 빌드의 설치 서비스는 다른 프로그램의 우선순위를 새로 낮추거나 작업 집합을 비우지 않습니다. 이전 버전에서 배경 메모리 양보(`memory.background_yield`, 기본 꺼짐)를 켠 경우에는 다음과 같았습니다. 켜져 있으면 등록 게임의 실행 파일이 시작될 때(런처만으로는 시작하지 않습니다) AsterCache 가 게임과 무관하고 최근 1분 동안 CPU 를 쓰거나 I/O 를 하지 않은 프로그램의 메모리 우선순위를 낮춰, Windows 가 예열 캐시보다 그 프로그램의 메모리를 먼저 가져가게 합니다. 그런 프로그램 가운데 큰 것부터 작업 집합도 비우지만, 가용 메모리에서 게임이 가져갈 것으로 보이는 양을 뺀 값이 `max(4 GiB, 물리 RAM / 4)` 미만일 때만, 그것도 모자라는 만큼만 비우고, 세션 중에는 다른 등록 실행 파일이 뜰 때 같은 조건이면 다시 비우고, 세션 시작 뒤 처음 5분 동안의 30초 점검과 그 뒤의 2분 점검에서는 캐시가 실제로 재사용되고 같은 조건일 때만 다시 비웁니다. 비워진 프로그램은 다시 쓸 때 페이지를 다시 가져와야 해서 잠깐 느려질 수 있습니다. 시험에서는 2 GiB 를 다시 참조하는 데 0.8초가 걸렸습니다. 비운 뒤 작업 집합이 내놓은 양의 절반 이상 다시 늘어난 프로그램은 그 세션에서 다시 비우지 않고, 한 프로그램은 한 세션에 최대 3번까지만 비웁니다. 쓰고 있는 프로그램(방송, 음성, 동영상을 재생하는 브라우저, 빌드)은 비우지 않고 메모리 우선순위를 "매우 낮음" 대신 "보통보다 낮음"(4)으로 낮추며(메모리가 모자란 동안에는 Windows 가 그 페이지를 예열 캐시보다 먼저 가져가므로 그 프로그램이 다시 쓸 때 느려질 수 있고, `memory.background_in_use_memory_priority` 를 `false` 로 두면 끕니다), 디스크 우선순위도 낮추므로 게임이 디스크를 읽는 동안 그 프로그램의 디스크 읽기는 느려질 수 있습니다. 게임 중에 새로 뜬 프로그램은 약 3초 안에 같은 우선순위 변경을 받습니다(이때 작업 집합은 비우지 않음, `memory.background_yield_fast`). 곧 쓰려고 하지만 최근 1분은 쉬던 프로그램은 쉬는 프로그램과 구별하지 못합니다. 의도된 동작이며 게임이 끝나면 우선순위를 되돌립니다. 게임·런처·안티치트 프로그램은 건드리지 않습니다. 실제 플레이에서 얼마나 달라지는지는 재지 않았습니다. [배경 메모리 양보](AUTO_MODE.ko.md#배경-메모리-양보)를 보십시오.

**배경 메모리 양보를 끄려면 어떻게 하나요?**
이전 C# 서비스의 설정입니다. 기본이 꺼짐입니다. 켰다가 다시 끄려면 `config.json` 에 `"memory": {"background_yield": false}` 를 넣으십시오(또는 키를 지우십시오). 배경 양보는 두고 다른 프로그램의 디스크(I/O) 우선순위만 건드리지 않게 하려면 `"memory": {"background_io_priority": false}` 를 넣으십시오. CPU 우선순위 부분은 기본으로 꺼져 있으며 `"memory": {"background_cpu_priority": true}` 를 넣으면 켭니다. 설정 탭에는 어느 쪽 스위치도 없습니다. 서비스가 5초 안에 파일을 다시 읽으며, 게임 세션 중에 껐으면 다음 30초 점검 때 우선순위를 되돌립니다. 게임 중에 새로 뜬 프로그램을 빨리 알아채는 부분만 끄려면 `"memory": {"background_yield_fast": false}` 를, 쓰는 중인 프로그램의 메모리 우선순위를 건드리지 않게 하려면 `"memory": {"background_in_use_memory_priority": false}` 를 넣으십시오. 이전 버전으로 되돌릴 때는 1.0.2 이하 버전이 `memory` 키를, 1.0.4 이하 버전이 `memory.background_io_priority`, `memory.background_cpu_priority`, `memory.keep_hold`, `memory.keep_hold_written_files` 를, 1.0.5 이하 버전이 `memory.keep_sparse` 를, 1.0.6 이하 버전이 `auto.idle_read_gib_per_day`, `memory.background_yield_fast`, `memory.background_in_use_memory_priority` 를 거부하므로 먼저 지우십시오(1.0.5 이하가 거부하는 `auto.relocate_layout`·`games[].layout` 을 포함한 버전별 전체 목록은 [설정](CONFIGURATION.ko.md)에 있습니다).

**게임이 실행되는 동안 작업 관리자에서 서비스의 메모리가 늘고 사용 가능 메모리가 줄어 보입니다. 왜 그런가요?**
이전 C# 서비스에서 `memory.keep_hold` 를 켠 경우(기본 꺼짐)에는 게임이 실행되는 동안 서비스가 그 게임의 예열 캐시 앞부분(최대 5 GiB, 중요도 순)을 자기 프로세스의 읽기 전용 매핑 뷰로 붙들어 Windows 가 그 페이지를 재사용하지 않게 합니다. 그 페이지는 원래 캐시에 있던 것이고, 이제 대기 목록 대신 서비스의 작업 집합과 "사용 중" 메모리로 셉니다. 그래서 "사용 가능" 이 같은 양만큼 줄어 보입니다. 페이지는 잠그지 않습니다. 가용 메모리가 2 GiB 아래로 내려가면 덜 중요한 쪽부터 내놓고, 게임이 끝나면 모두 내놓습니다. 안티치트가 트레이스를 금지하는 게임은 붙들지 않습니다. 붙든 파일의 크기를 줄이는 게임의 쓰기는 뷰를 닫을 때까지 실패하므로(오류 1224), 게임이 쓰는 파일은 [SOLAR](SOLAR.ko.md#게임이-실행되는-동안의-붙들기-memorykeep_hold)의 조건을 만족할 때만 붙듭니다. 다시 끄려면 `config.json` 에 `"memory": {"keep_hold": false}` 를 넣거나 키를 지우십시오. `"memory": {"keep_hold_written_files": false}` 는 게임이 쓰는 파일만 끕니다. 끊김이 줄어드는지는 확립되지 않았습니다. 한 PC 에서 Call of Duty 를 네 번 플레이한 기록으로는 다른 변경과 효과를 가를 수 없었고(README 의 1.0.5 항목), 다른 게임은 재지 않았습니다.

**"캐시가 식는다"는 무슨 뜻인가요?**
예열한 데이터는 파일 캐시에 있습니다. 파일 캐시는 보통 RAM 이라서, 다른 프로그램이 메모리를 필요로 하거나 다른 파일을 읽으면 Windows 가 도로 가져갑니다. 게임 데이터의 일부를 가져가면 그 부분의 캐시가 식은 것이고, 그 부분을 읽으면 다시 HDD 로 갑니다. 이전 C# 서비스의 재예열 점검은 8곳에서 1 MiB 씩 읽어(상주 서비스는 4 KiB 표본 64개를 읽습니다) 그중 2곳 이상이 2 ms 를 넘으면 캐시가 식었다고 봅니다. 읽는 동안 시스템의 페이지 읽기 수도 표본 크기에 걸맞게 늘었을 때만 느린 곳으로 세므로, 다른 작업이 CPU 를 쓰는 중에 캐시에 있는 표본이 느리게 읽힌 것은 식었다고 보지 않습니다(설치본에서는 아직 확인하지 않았고, 아래 수치는 이 규칙 이전에 잰 값입니다). 시험 PC 에서 전체 예열이 끝난 뒤 처음 식었다고 판정한 점검까지 걸린 시간의 중앙값은 League of Legends 29.0분, Call of Duty 71.5분이었고(점검은 약 10분마다 돕니다), 2026-11-11 이후 점검의 47%(League of Legends)와 71%(Call of Duty)가 캐시가 식었거나 일부가 식었다고 판정했습니다. [SOLAR](SOLAR.ko.md)는 캐시를 메모리 안에서 다시 참조해 더 오래 남게 합니다. 실제 플레이에서 도움이 되는지는 재지 않았습니다.

**SOLAR 를 끄려면 어떻게 하나요?**
`config.json` 에 `"memory": {"standby_ladder": false}` 를 넣으십시오. 설정 탭에는 스위치가 없습니다. 이전 C# 서비스는 5초 안에 파일을 다시 읽고 그 뒤로는 캐시를 다시 참조하지 않았으며, 예열 자체와 재예열 점검은 영향이 없습니다. 1.0.3 이하 버전으로 되돌릴 때는 그 버전들이 `memory.standby_ladder` 를 거부하므로 먼저 지우십시오([설정](CONFIGURATION.ko.md)).

**안티치트 게임에서 안전한가요?**

Easy Anti-Cheat·BattlEye 게임은 자동 디스크 기록과 상주 시작 시 접근과 읽기 전용 매핑 유지를 제한적으로 허용합니다. 기록은 시스템 전체 I/O 표본을 쓰고 상주 동작은 서비스 프로세스에서 읽기 전용 매핑을 쓰며, 두 경로 모두 게임·런처·안티치트 프로세스를 열지 않습니다. `auto.trace=false` 는 자동 기록을 끕니다. 게임별 `mode=relocate_only` 는 기록을 유지하면서 상주 시작 시 접근·매핑 유지를 끄고, `mode=off` 또는 `paused=true` 는 새 작업을 멈춥니다. 제조사의 반응은 확인하지 못했으며 계정 제재를 보증하지 않습니다.
AsterCache 는 게임 프로세스의 메모리를 읽거나 바꾸지 않습니다. 자기 프로세스에서 파일을 읽고, Windows 이벤트 추적으로 파일 읽기를 관찰하며, 게임이 종료된 뒤에만 파일을 옮깁니다. 이전 C# 서비스가 다른 프로그램에 하던 일은 등록 게임의 세션 동안으로 한정됐고, 이 빌드의 설치 서비스는 하지 않습니다. 게임과 무관한 프로그램의 메모리 우선순위와 디스크(I/O) 우선순위를 낮추고(`memory.background_io_priority`, 기본 켜짐이며 CPU 우선순위 등급은 `memory.background_cpu_priority` 를 켰을 때만), 쉬는 프로그램의 작업 집합은 메모리가 모자랄 때만(세션 중에는 캐시도 실제로 재사용될 때만) 비우며, 게임·런처·안티치트 프로세스를 바꾸려고 열지는 않습니다. 새로 허용한 두 동작(자동 디스크 기록, 상주 시작 시 접근과 읽기 전용 매핑 유지)은 프로세스 핸들을 전혀 열지 않습니다. 그와 별개로 전부터 모든 게임에서 도는 조회 전용 핸들(`PROCESS_QUERY_LIMITED_INFORMATION`)이 있습니다. 새로 뜬 프로세스의 실행 파일 이름 확인, 게임이 끝날 때 그 프로세스가 읽은 바이트 기록, 자동 발견 후보 확인에 씁니다. 게임 프로세스를 같은 방식으로 조회하는 시작 스트림과 단계 스트림은 Easy Anti-Cheat·BattlEye 게임에서는 시작하지 않습니다([안티치트 호환](ANTICHEAT.ko.md)). 다만 통제된 검증은 하지 않았고 한 PC 의 사용 기록만 있으며, 계정 제재 여부는 보증하지 않습니다. 새 범위의 동작을 끄려면 `auto.trace=false` 로 자동 기록을 중지하십시오. 게임별 `mode=relocate_only` 는 기록을 유지하면서 상주 시작 시 접근·매핑 유지를 끄고, `mode=off` 또는 `paused=true` 는 해당 게임의 새 작업을 멈춥니다. [안티치트 호환](ANTICHEAT.ko.md)을 보십시오.

**게임이 실행하자마자 꺼집니다. AsterCache 때문인가요?**
꼭 그렇지는 않으며, AsterCache 는 게임이 꺼지는 것을 막지 않습니다. 게임이 실행 직후 꺼지는 이유는 많고, 다른 프로그램이 올린 커널 드라이버도 그중 하나입니다. AsterCache 가 하는 일은 그 패턴을 알아채는 것입니다. `auto.quick_exit_seconds`(기본 90초)보다 짧은 세션은 짧은 종료로 세고, 10분 안에 그 게임을 다시 실행하면 서비스가 그 실행에서 부가 작업을 건너뜁니다. 정상 세션으로 연속이 초기화될 때까지는 한 번만 그렇게 하며, 그 실행에서는 시작 스트림, 단계 스트림, 게임 시작 때 예열 캐시의 다시 참조와 붙들기, 자동 트레이스, 로딩 경계 읽기, 배경 메모리 양보, 트리거 예열을 하지 않습니다. 짧은 종료가 두 번 연속되면 마지막 정상 실행(기본값으로는 5분 이상 이어진 세션) 뒤 새로 올라온 커널 드라이버를 나열합니다. 볼 곳은 `service.log`(`exited quickly`, `quick exit N in a row`, `backing off for this run`), 트레이 알림, 상태 탭의 그 게임 카드("실행 직후 꺼짐 N회, 새 드라이버: ...")입니다. 읽는 법: 부가 작업을 건너뛴 실행도 꺼졌다면(`backed-off run: exited too`) 서비스가 부가 작업을 하지 않았는데도 꺼진 것이라 원인이 다른 데 있을 가능성이 높지만 그것이 증명은 아닙니다. 부가 작업을 건너뛴 실행이 살아남았다면 로그는 앞선 종료에 서비스가 관여했을 수도 있고 프로그램이 스스로 다시 시작했을 수도 있다고만 적으며 어느 쪽인지는 단정하지 않습니다. 드라이버 목록은 단서이지 원인 확정이 아닙니다. `none` 은 새 드라이버가 없다는 뜻이고, `unavailable` 은 이번에 목록을 읽지 못했다는 뜻이며, `unknown (no normal run recorded)` 는 비교할 정상 실행이 없다는 뜻입니다. 새 드라이버가 다른 프로그램의 것이면 그 프로그램을 닫거나 멈추고 다시 실행해 보십시오. AsterCache 를 의심에서 빼려면 서비스를 중지하고 비교하십시오. 자동 모드를 끄거나 `auto.ignore_exes` 에 넣는 것만으로는 이미 등록된 게임의 모든 동작이 멈추지 않습니다(예를 들어 옛 C# 시작 스트림에는 따로 스위치 `auto.start_stream_enabled` 가 있습니다. 새 상주 시작 시 접근·매핑 유지는 게임별 정책과 안티치트 게이트를 따릅니다). 드라이버 목록 조회는 프로그램 이름을 지목하지 않으며 프로세스를 열지 않습니다([자동 모드](AUTO_MODE.ko.md#6-게임-실행-중)). 시험 PC 한 대에서 가벼운 게임을 직접 꺼 보며 확인했고, 스스로 꺼지는 게임으로는 확인하지 않았습니다.

**게임 업데이트 뒤에는 어떻게 되나요?**
패치로 파일이 바뀌면 저장해 둔 계획과 맞지 않을 수 있습니다. AsterCache 는 옮기기 전에 계획을 확인해 바뀐 파일은 건너뛰고, 배치가 흐트러졌는지 점검하고(기본 1440분마다, 점검이 보류되었거나 이어갈 작업이 있으면 5분 뒤 다시) 흐트러졌으면 계획을 다시 적용합니다. 자동 모드에서는 바뀐 파일을 다시 학습하며, 계획 데이터의 절반 이상이 바뀌었으면 트레이스와 계획 전체를 `.stale` 로 치웁니다. 실제 게임 업데이트로는 아직 시험하지 않았습니다. [자동 모드](AUTO_MODE.ko.md)를 보십시오.

**게임을 끄고 곧바로 다른 게임을 켰는데 두 번째 게임이 느리게 로딩됩니다. 예열은 됐나요?**
다음 게임의 예열 가능 여부는 상주 계획과 디스크·메모리 상태에 따르며, 실제 플레이에서는 아직 확인하지 않았습니다. 아래는 이전 C# 예열의 동작입니다. 게임은 프로세스가 사라지고 60초가 지나야 꺼진 것으로 보는데, 예전 버전에서는 그동안 런처가 시작한 예열이 거절되어 뒤로 미뤄졌습니다. 이전 C# 서비스는 그 디스크에 남은 게임이 이 확인을 기다리는 게임뿐이면 런처가 시작한 예열이 읽을 수 있게 했습니다. 게임이 실제로 실행 중일 때는 읽지 않습니다. 첫 번째 게임이 아직 실행 중이라 런처의 예열이 거절됐다면, 런처가 아직 열려 있는 한 그 게임이 사라진 것을 처음 본 때 한 번 다시 시도합니다. `service.log` 의 `prewarm triggered by` 와 `retrying the refused trigger prewarm` 줄을 보십시오([자동 모드](AUTO_MODE.ko.md#4-예열)).

**SMR 인지 CMR 인지가 중요한가요?**
SMR 드라이브(WD20EZAZ) 1대만 측정했고 CMR 은 측정하지 않았습니다. 헤드 이동을 줄이는 것이므로 둘 다 도움이 될 것으로 보지만 검증하지 않았습니다. SMR 은 처음 한 번 옮길 때 쓰기가 느려질 수 있습니다.

**첫 실행이 꼭 필요한가요?**
재배치에는 게임이 실제로 읽는 기록(트레이스)이 필요합니다. 이전 C# 서비스는 첫 실행 전에 맞는 공유 프로필을 먼저 찾고, 그다음 게임의 Windows 프리페치 기록을 보았습니다. 둘 다 첫 실행 기록을 대신하는 트레이스(부트 트레이스)로 쓰여 재배치를 일찍 시작할 수 있었습니다. 현재 상주 예열에는 기록으로 학습한 집합 또는 기존 예열 범위가 필요하며, 이전 C# 서비스는 기록이 없어도 예열했습니다. 설치 폴더가 1024 MiB(`auto.full_prewarm_max_mib`) 이하이고 가용 메모리에서 예비량을 뺀 값 안에 들어가는 게임은 폴더 전체를, 더 큰 게임은 엔진의 파일만 예열하며, 효과는 아직 측정하지 않았습니다. 다른 PC 에서 만든 기록은 `aster profile import` 로 가져올 수 있습니다([사용법](USAGE.ko.md#aster-명령)).

**처음 실행도 빨라지나요?**
원칙적으로 아닙니다. 첫 실제 플레이는 게임이 읽는 것을 기록합니다. 첫 실행과 두 번째 실행의 실제 로딩 시간 차이는 측정하지 않았습니다. 이전 C# 서비스는 기록 없는 예열(작은 게임은 폴더 전체, 큰 게임은 엔진 파일)이나 트레이스 대신 쓰는 그 게임의 Windows 프리페치 기록을 썼으며, 이것과 시작 스트림이 실제 로딩 시간에 준 효과는 재지 않았습니다. 첫 실행 선행 읽기는 실험 기능이며, 첫 실행 선행 읽기 실험 E7~E7f 측정에서 이득이 없어 기본 꺼짐입니다(`auto.learn.enabled`, [RESULTS_SUMMARY](RESULTS_SUMMARY.ko.md) 참고).

**자동 업데이트를 끌 수 있나요?**
네. 설정 탭의 **업데이트** 카드에서 **끄기**를 고르거나, 설치하지 않고 알림만 받으려면 **알림만**을 고르십시오. 같은 설정이 `config.json` 의 `update.mode`(`auto`, `notify`, `off`)입니다. `update.prerelease` 가 `true` 가 아니면 프리릴리스는 제안하지 않습니다.

**자동 업데이트는 무엇을 내려받고, 언제 설치하나요?**
트레이는 시작 5분 뒤와 그 뒤 24시간마다 공식 GitHub 릴리스를 확인합니다. 현재보다 새로운 버전의 `AsterCache-v<버전>-win-x64-setup.exe` 만 GitHub 에서 받고, 설치 프로그램의 SHA-256 을 릴리스 파일에 붙은 해시값(digest)이나 `SHA256SUMS.txt` 와 대조합니다. 둘 다 없으면 설치하지 않습니다. 조용한 설치는 설치된 트레이를 관리자 권한으로 실행 중이고, 등록된 게임이 실행 중이 아니며, 재배치가 진행 중이 아닐 때만 합니다. 설치 프로그램은 `/SILENT` 로 실행되고 끝나면 트레이가 다시 뜹니다. 그 밖의 경우에는 새 버전을 알리기만 하거나, zip 으로 실행했거나 관리자 권한이 없으면 릴리스 페이지를 엽니다. 같은 버전의 설치를 두 번 시도해도 설치된 버전이 바뀌지 않으면 그 뒤로는 알리기만 합니다. 확인이나 받기가 실패하면 15분, 1시간, 6시간 뒤에 다시 시도합니다. 서비스는 업데이트를 내려받지 않으며, 네트워크를 쓰는 것은 공유 프로필을 HTTPS 로 받을 때(자동 모드와 `auto.shared_profiles` 가 켜져 있는 동안 대략 주 1회)뿐입니다. 이 조용한 설치는 아직 실기기에서 확인하지 않았습니다.

**진단 ZIP 에는 무엇이 들어가나요?**
관리 창의 **로그** 탭에서 **진단 내보내기**를 누르면 고른 위치에 ZIP 파일 하나를 만듭니다. `info.txt`(트레이·서비스·OS 버전, .NET 런타임), `config.json`, `tray.json`, `auto_status.json`, `prewarm_status.json`, `play_samples.json`, `logs/service.log` 와 `logs/tray.log` 의 마지막 2,000줄, 그리고 무엇을 넣고 무엇을 뺐는지 이유와 함께 적은 `manifest.txt` 가 들어갑니다. 합계는 20 MiB 이하입니다. 게임 폴더는 읽지 않습니다. 경로와 본문의 사용자 이름, URL 의 사용자 정보, 토큰 모양의 문자열, token·secret·password 등이 이름에 든 JSON 값은 자리 표시로 가립니다. 가림은 규칙 기반이라 완전하지 않으므로 공유하기 전에 내용을 확인하십시오. 네트워크로는 아무것도 보내지 않습니다.

**게임 하나만 제외할 수 있나요?**
네. **게임** 탭에서 게임을 고르고 **게임 설정**을 누른 뒤, **일시 중지**를 켜거나 정책을 **사용 안 함**으로 바꾸십시오. 둘 다 그 게임에 새 작업을 시작하지 않습니다. 다시 등록되지 않게 하려면 **제거**를 누르거나 그 exe 를 `auto.ignore_exes` 에 넣으십시오. 게임을 목록에서 빼도 파일은 그대로 남습니다.

**Wallpaper Engine 처럼 계속 켜져 있는 프로그램도 최적화하나요?**
아니요. 게임이 아니고 한 번 띄우면 계속 켜져 있는 데스크톱 유틸리티(Wallpaper Engine, YoloMouse, Lossless Scaling, OBS Studio, SteamVR 등)는 자동 등록에서 제외하며, 이미 등록된 항목은 서비스가 시작된 뒤 한 번 등록 해제합니다. 그 밖의 프로그램은 게임 탭에서 제거하면 다시 등록되지 않습니다.

**벤치마크나 개발 중인 프로그램이 게임으로 등록되나요?**
깃 작업 폴더(실행 파일의 폴더 자신이나 위쪽 8단계 안에 `.git` 이 있는 곳) 안의 프로그램은 읽기량 휴리스틱이 게임으로 자동 등록하지 않습니다. 이미 잘못 등록된 항목은 서비스가 지우지 않으므로 관리 창에서 지우십시오. 지우면 그 실행 파일 이름이 `auto.ignore_exes` 에 들어가 다시 자동 등록되지 않습니다. 개발 중인 게임은 게임 탭에서 직접 등록할 수 있고, 직접 등록한 항목에는 이 규칙을 적용하지 않습니다. 깃 저장소 아래에 둔 스토어 라이브러리의 게임은 휴리스틱 자동 등록에서 빠지지만 런처 발견은 그대로입니다.

**파일이 망가질 수 있나요?**
옮길 때마다 SHA-256 으로 검증하고, 되돌릴 수 있는 저널에 기록합니다. 그래도 AsterCache 는 실제 데이터를 옮기므로 중요한 드라이브는 먼저 백업하십시오. [안전 장치](DEVELOPMENT.ko.md#안전-장치)를 보십시오.

## 문제 해결

**설정을 저장할 권한이 없다고 나옵니다.**
데이터 폴더는 관리자만 쓸 수 있습니다. 관리 창을 관리자 권한으로 다시 실행하십시오.

**게임을 추가하거나 제거했는데 반영되지 않습니다.**
서비스는 `config.json` 을 5초마다 다시 읽으므로 보통 다시 시작하지 않아도 반영됩니다. 새 설정이 검증에 실패하면 옛 설정을 유지하고 이유를 `service.log` 에 남깁니다.

**트레이에 "서비스 재설치 필요"가 표시됩니다.**
트레이 갱신은 서비스 실행 파일을 바꾸지 않습니다. 설치 프로그램으로 서비스를 다시 설치하십시오.

**재배치 명령이 `not_admin` 으로 끝납니다.**
재배치, 되돌리기, 볼륨 명령은 관리자 PowerShell 에서 실행하십시오.

**예열이 실행되지 않았습니다.**
이전 C# 예열이 건너뛴 이유는 `service.log` 에 남습니다. 현재 상주 읽기의 중단 사유는 `resident\resident.log` 에서 확인합니다(기다림은 `lifting waits (disk_busy, ...)` 꼴로 10분에 한 줄, 몫을 다 쓰면 `game_daily_read_budget_exhausted`). 가용 RAM 이 부족하거나, 게임이 실행 중이거나, 쿨다운(마지막 예열 뒤 다시 예열하지 않는 시간, `prewarm.cooldown_min`, 기본 30분) 중(표본 읽기가 캐시가 식었음을 보이면, 예를 들어 재부팅 뒤에는 쿨다운이 적용되지 않습니다)이거나, 계획 파일이 없는 경우입니다. 게임 실행 여부는 그 게임에 등록된 실행 파일 이름으로만 봅니다. `aster status` 의 `prewarm` 항목에서도 확인할 수 있습니다.

**예열이 `partial` 로 끝나거나 로그에 메모리 때문에 멈췄다고 나옵니다.**
가용 메모리에 예열 목록 전체가 들어가지 않아 앞쪽 부분만 읽은 것입니다. 앞쪽 부분을 목록 순서대로 읽는 도중 메모리가 예비량 아래로 내려가도 예열은 읽은 것을 버리지 않습니다. 그 시점에 들어가는 양까지만 더 읽고 그만큼을 부분 예열로 남깁니다. 나머지는 가용 메모리가 읽은 양 + 256 MiB + 예비량(`prewarm.min_free_ram_mib`, 기본 4,096 MiB)을 넘으면 읽으며, 멈춘 뒤 2분 안에는 읽지 않습니다. 예비량과 캐시 예산은 이 때문에 낮추지 않습니다. 목록 전체를 읽은 예열은 `partial` 로 기록되지 않습니다. 저장된 계획이 아직 옮기지 못한 부분만 담고 있는 게임에서는 예전 버전이 그렇게 기록하기도 했습니다(예: `partial 1164/1306 MiB`). `service.log` 에서 볼 줄은 다음과 같습니다.
- `<게임>: prewarm read the first N of M MiB, the rest does not fit in memory (available A MiB, reserve R MiB) [<사유>]`: 읽기가 한도에서 끝났고 읽은 만큼을 부분 예열로 남겼다는 뜻입니다. 오류가 아닙니다.
- `<게임>: supplement waits for memory (read X MiB, room for Y MiB)`: `max(256 MiB, 읽은 양의 5%)` 이상 더 들어가지 않아 나머지를 아직 읽지 않는다는 뜻입니다. 어떤 창의 계획 목록이 창이 차기 전에 끝났으면 X 뒤에 `of a W MiB window whose plan list ended there` 가 붙고, X 대신 그 창 W 와 비교합니다. 기다리는 동안 디스크에서 아무것도 읽지 않습니다.
- `<게임>: prewarm stopped by memory; kept the N of M MiB read as partial`
- `<게임>: prewarm skipped (stopped by memory less than 2 min ago) [<사유>]`
- `<게임>: prewarm done (...): ..., room X MiB, available Y MiB` 와 `rewarm check: cold (..., available N MiB)`. 그 시점의 메모리를 보여 줍니다.
- `<게임>: prewarm list gained N MiB of blocks outside the full zone`. 가득 찬 존(재배치 영역: 기록된 블록을 옮겨 모은 디스크 구간)에 더는 들어가지 않는 블록을 아무것도 옮기지 않고 예열 목록에 더했다는 뜻입니다.

**로그의 `background yield` 줄은 무슨 뜻인가요?**
[배경 메모리 양보](AUTO_MODE.ko.md#배경-메모리-양보)가 남기는 줄이며 프로그램 이름이나 경로 없이 개수와 크기만 담습니다(세션이 끝날 때 한 번 남는 쓰고 있어 건드리지 않은 프로그램의 이름별 작업 집합 줄만 예외로 경로 없는 이름 5개를 담고, 그 밖의 프로그램 이름은 경로 없이 세션이 도는 동안의 `background_yield.json` 에만 적힙니다).
- `background yield (game started): trimmed N processes (X MiB reclaimed of W MiB working set, shortfall Y MiB), memory priority lowered for M, I/O priority lowered for L, CPU priority lowered for C, P in-use processes spared (Q MiB working set), available B MiB, expected game use G MiB, floor F MiB`: 등록 게임의 실행 파일이 시작됐고 가용 메모리에서 게임 예상 사용량을 뺀 값이 하한보다 모자랄 때 남습니다. N개 프로그램의 작업 집합을 비웠고(비운 직후 다시 읽어 구한 실제 회수량이 합계 X MiB 이고 비우기 전에는 W MiB 였으며, 모자라는 Y MiB 만큼만 큰 것부터, 32 MiB 이상이고 쓰고 있지 않은 프로그램만 비움), M개 프로그램의 메모리 우선순위를, L개 프로그램의 디스크(I/O) 우선순위를 보통에서 낮음으로, C개 프로그램의 CPU 우선순위 등급을 보통에서 "보통보다 낮음"으로 낮췄고(`memory.background_cpu_priority` 를 켜지 않으면 0), 최근 1분 동안 CPU 를 쓰거나 I/O 를 한 P개 프로그램은 비우지 않았고 메모리 우선순위를 "매우 낮음"으로 낮추지도 않았다는 뜻입니다(P 뒤의 괄호에는 그 프로그램들이 쥔 작업 집합의 합 Q MiB 가 있고(작업 집합을 읽지 못한 프로그램이 있으면 `K without a reading` 이 이어 붙고, 하나도 읽지 못했으면 `working set unreadable` 로 적힙니다), `memory priority set below normal for U of them` 가 이어 있으면 그 가운데 U개는 "보통보다 낮음"(4)을 받았습니다). G 는 플레이 기록에서 본 그 게임의 보통 메모리 사용량(기록이 없으면 8,192 MiB)이고 F 는 하한입니다. `trimmed 0` 은 대상이 없었거나 하나도 열지 못했다는 뜻입니다.
- `background yield (game started): memory priority lowered for M, I/O priority lowered for L, CPU priority lowered for C, P in-use processes spared (Q MiB working set), no trim needed (available A MiB, expected game use G MiB, floor F MiB)`: 가용 메모리에서 게임 예상 사용량을 뺀 값이 하한 이상이어서 우선순위만 낮추고 작업 집합은 비우지 않았다는 뜻입니다.
- `background yield maintenance in S s: fast path saw N new processes (E not eligible), memory priority lowered for M, set below normal for U in-use, switched for W, I/O priority lowered for L, CPU priority lowered for C, F failed (a access denied, b ended, c other)`: 2분마다 하는 점검과 세션 끝(이때는 `in S s` 가 없음)에, 값 중 하나라도 0 이 아닐 때만 남습니다. 게임 중에 새로 뜬 프로그램 N개를 연속 두 번의 점검(1.5초 간격)에서 보았고 그 가운데 E개는 건드리지 않았으며(평소의 제외 규칙, 읽기 전에 사라진 것. 2분 점검이 먼저 고른 것은 N 에만 들어감), M개는 "매우 낮음"을, U개는 "보통보다 낮음"(쓰고 있거나 아직 판정하지 못한 것)을 메모리 우선순위로 받았고, W개는 쉬게 되었거나 일을 시작해 메모리 우선순위 값이 바뀌었으며, L·C 는 디스크·CPU 우선순위, F 는 쓰기에 실패한 수이고 사유별로 나뉩니다: a개는 권한이 없어 거부됐고, b개는 프로그램이 끝났거나 그 프로세스 번호를 이제 다른 프로그램이 써서 쓰지 않았으며, c개는 그 밖의 이유로 실패했습니다(상태 파일을 쓰지 못한 경우 포함). 작업 집합을 비우거나 되돌리다 실패한 쓰기도 그 뒤에 남는 이 줄에 함께 셉니다. 되돌리지 못하고 남은 항목이 있으면 다시 시도하려고 남긴 수와, 프로그램이 값을 스스로 바꿔 건드리지 않은 수도 줄에 붙습니다.
- 런처나 다른 트리거 프로그램만으로는 `background yield` 줄이 남지 않습니다. 등록 게임의 실행 파일이 시작될 때만 양보가 시작됩니다. 60초 안에 세션이 이미 시작됐으면 남지 않습니다.
- `background yield: trimmed again N processes (X MiB reclaimed of W MiB working set), shortfall Y MiB, cache repurposed R MiB in S s, A regained and B at the limit of 3 trims and C not grown skipped, P in-use processes spared (Q MiB working set), available M MiB, expected game use G MiB, floor F MiB`: 게임 중에 캐시가 실제로 재사용됐고(직전 S초 동안 R MiB, 512 MiB 이상) 마지막 비우기로부터 2분 이상(세션 시작 뒤 처음 5분의 30초 점검에서는 어느 경로든 마지막 비우기 시도 뒤 28초 이상) 지났으며 가용 메모리가 Y MiB 모자라서, 고른 프로그램 가운데 쓰고 있지 않은 큰 것부터 비우기 전 작업 집합의 합이 부족분에 이를 때까지 비웠다는 뜻이고, X MiB 는 비운 직후 읽은 실제 회수량입니다. A개는 내놓은 양의 절반 이상을 되찾아 메모리를 다시 쓰는 것으로 판정돼 그 세션 동안 두었고, B개는 이미 3번 비웠으며(세션당 상한), C개는 마지막으로 비운 뒤 충분히 늘지 않았습니다. 줄 끝에 `regain check: F processes checked for the first time, N newly marked as regained half or more of what was reclaimed (Z MiB regained)` 가 붙을 수 있고, 먼저 비운 프로그램의 작업 집합이 내놓은 양의 절반 이상 다시 늘었는지 확인한 결과입니다. 프로그램은 표시되기 전까지 2분 점검과 처음 5분의 30초 점검마다 확인하고, 한 프로그램은 최대 3번, 한 세션의 프로그램 전체는 비우기 전 작업 집합의 합이 물리 메모리의 절반에 닿을 때까지만 비웁니다.
- `background yield: not trimmed, memory is sufficient (...)`, `background yield: not trimmed, condition not met (...)`, `background yield: not trimmed, no candidates (...)`: 세션 시작 뒤 처음 5분의 30초 점검이나 그 뒤의 2분 점검에서 비우지 않았다는 뜻이고 사유는 각각 가용 메모리가 충분했거나, 조건이 맞지 않았거나(괄호 안에 마지막 비우기 뒤 2분 미만(30초 점검은 28초 미만), 캐시 재사용 512 MiB 미만, 메모리 통계를 읽지 못함 가운데 어느 것인지 적힘), 비울 프로그램이 남지 않았다는 것입니다(작업 집합이 내놓은 양의 절반 이상 다시 늘어 표시된 것, 상한에 닿은 것, 늘지 않은 것, 있으면 마지막으로 비운 지 2분이 안 된 것의 수가 적힘). 같은 종류는 사유가 바뀔 때까지 한 번만 남깁니다. `background yield: not trimmed, session limit reached (...)` 는 그 세션이 이미 물리 메모리의 절반만큼 비웠다는 뜻이고, `background yield: trimming failed for N processes (...)` 는 한 회차의 쓰기가 모두 실패했다는 뜻입니다(사유가 적힘). `condition not met (no earlier reading ...)` 는 캐시 재사용을 견줄 이전 값이 없다는 뜻이며 통계를 읽지 못한 경우와 다릅니다.
- `background yield: in-use processes spared in this session, largest working set seen per name (MiB): a 500, b 150, ..., N other names M`: 세션이 끝날 때 한 번 남으며, 세션 동안 쓰고 있어 건드리지 않은 프로그램을 이름별로 합친 작업 집합의 최댓값이 큰 5개와 나머지의 이름 수(N)·합(M)입니다. 이름은 256개까지 기억하며 넘으면 N 뒤에 `+` 가 붙습니다. 값은 틱마다 이미 읽는 시스템 전체 프로세스 조회에서 가져오며 프로세스를 열지 않습니다.
- `background yield: memory lists unavailable, trimming once per session`: Windows 의 메모리 통계를 읽을 수 없어서 시작 때(가용 메모리가 모자랄 때) 작업 집합을 비울 수는 있지만 그 뒤 처음 5분의 30초 점검과 2분 점검에서는 다시 비우지 않는다는 뜻입니다.
- `background yield ended: memory priority restored for N processes (K inherited), I/O priority restored for M processes, CPU priority restored for C processes`: 세션이 끝났고 N개 프로그램의 메모리 우선순위(그중 K개는 세션 중에 낮춘 프로그램이 띄운 프로그램)와 M개 프로그램의 디스크 우선순위를 원래대로, C개 프로그램의 CPU 우선순위 등급을 보통으로 되돌렸다는 뜻입니다(그 사이 등급이 바뀐 프로그램은 세지도 건드리지도 않습니다). 줄 끝에 `, P left pending for a retry, Q left alone because the program changed them, F failed (a access denied, b ended, c other)` 가 붙을 수 있습니다. P개는 아직 되돌리지 못해(값을 읽지 못했거나 쓰기가 거부됨) 상태 파일에 남아 30초마다 다시 시도하고(최대 10번 또는 10분), Q개는 서비스가 설정한 뒤 프로그램이나 사용자가 값을 바꿨으므로 덮어쓰지 않았다는 뜻입니다.
- `background yield: N processes started during this session still have a low memory or I/O priority and were not restored (no confirmed parent): name xN, ...`: 세션이 끝난 뒤, 세션 중에 생겼고 되돌리기 기록에 없었으며 지금 메모리 또는 I/O 우선순위가 서비스가 쓰는 낮은 값인 프로세스가 N개라는 뜻입니다(많은 이름 위주로 보임, 스스로 낮은 값으로 시작한 프로그램도 함께 셈). 낮춘 프로그램과의 부모 관계를 확인하지 못해 건드리지 않았습니다. 최대 200개를 읽어 낮은 값인 것만 센 집계이며 놓친 자식 전부를 세지는 않습니다. 없으면 남기지 않습니다.
- `background yield: retried restoring after the session ended (T/10): memory priority restored for N processes, I/O priority for M, CPU priority for C`: 세션이 끝난 뒤 또는 시작 때 남은 항목을 30초 점검이 다시 시도했다는 뜻입니다(재시도가 끝나면 `background yield: giving up restoring after the session ended, R left in the state file for the next start` 줄이 따로 남습니다). 다시 시도하는 항목이 남은 채 새 세션이 열리면 그 세션 동안에는 재시도하지 않고, 세션이 끝날 때 그 세션의 항목과 함께 되돌리기를 다시 시도합니다. 재시도 한도(10번 또는 10분)는 세션이 끝날 때마다 새로 주어집니다.
- `background yield: restored memory priority for N processes left by the previous run, I/O priority for M, CPU priority for C`: 서비스가 시작될 때, 직전 실행이 비정상 종료했던 경우입니다.
- `background yield: I/O priority restored for N processes (setting turned off)`: 세션 중에 `memory.background_io_priority` 를 꺼서 디스크 우선순위만 되돌렸다는 뜻입니다.
- `background yield state file not written: <예외 형식>`: `background_yield.json` 을 쓰지 못해서 그때는 우선순위를 낮추지 않았다는 뜻입니다(작업 집합은 그래도 비웁니다). 오류와 함께 남는 `background yield failed` 는 그 밖의 실패이며 서비스의 나머지에는 영향이 없습니다.

**로그의 `ladder` 와 `cache refreshed` 줄은 무슨 뜻인가요?**
[SOLAR](SOLAR.ko.md)가 `service.log` 에 남기는 줄입니다(`ladder` 는 예열 뒤 캐시를 읽은 순서의 역순으로 메모리 안에서 다시 참조하는 동작, 곧 디스크를 읽지 않고 이미 캐시에 있는 페이지를 읽어 Windows 가 그 페이지를 최근에 쓴 것으로 보게 하는 동작을 SOLAR 가 부르는 이름입니다). 전체 목록은 [켜졌는지 확인하는 법](SOLAR.ko.md#켜졌는지-확인하는-법)에 있습니다.
- `<게임>: ladder ordered N MiB in S s`: 예열 직후 그 게임의 캐시 N MiB 를 읽은 순서의 역순으로, 디스크 읽기 없이 참조했다는 뜻입니다.
- `<게임>: cache refreshed in memory: N MiB in S s (R MiB repurposed of A MiB ahead)`: Windows 가 다시 쓴 캐시가 R MiB 로, 그 게임의 페이지보다 먼저 재사용될 A MiB 에 가까워져서 캐시를 다시 참조했다는 뜻입니다.
- `<게임>: ladder found data missing from memory (K slow pieces, N MiB read from disk), left to the rewarm check`: 목록 일부가 이미 캐시에 없었다는 뜻입니다. 참조하기를 멈췄고, 다음 재예열 점검이 표본이 캐시에 남아 있는 것처럼 보여도 그 게임을 다시 예열합니다(`rewarm check: part of the list is not in memory (found by the ladder), prewarming again (cooldown ignored)`).
- `<게임>: cache refresh skipped, the samples are cold (...), left to the rewarm check`: 새로 고치기 전의 표본 점검이 캐시가 식었음을 보여서 재예열 점검에 맡겼다는 뜻입니다.

**로그의 `cooldown ignored`, `yields`, `preempted` 줄은 무슨 뜻인가요?**
- `<게임>: cooldown ignored, the cache is cold [service start]`(또는 `[trigger <exe>]`): 그 게임이 쿨다운 안이었지만, 표본 읽기가 캐시가 식었음을 보여서(예: 재부팅 뒤) 그래도 예열했다는 뜻입니다.
- `service start prewarm waits for 60 s after boot and 20 s of idle disk`, `held prewarm triggers released: N (boot + idle disk)`: 서비스 시작 예열과 부팅 때 보류된 런처 예열이 그 조건만 기다린다는 뜻입니다([부팅 직후](AUTO_MODE.ko.md#부팅-직후)).
- `boot prewarm release: uptime U s, idle since S s, C checks (B not idle), last disk X MiB/s`: 보류한 런처 예열이 그 시각에 풀린 이유입니다. 그때까지 PC가 켜져 있던 시간, 한가한 구간이 시작된 시각, 한가함을 확인한 횟수(5초마다)와 그중 한가하지 않았던 횟수, 마지막으로 본 디스크 처리량을 보여 줍니다.
- `<게임>: prewarm yields to other disk activity (low I/O priority)`, 그리고 `prewarm done` 줄 끝의 `, yielded N.N s`: 다른 프로그램이 같은 디스크를 읽고 있어서 예열이 모두 합쳐 N.N초 동안 낮은 I/O 우선순위로 읽었다는 뜻입니다. `<게임>: prewarm back to normal I/O priority after N.N s at low` 는 보통 우선순위로 처음 돌아온 때이고, 핫 집합 예열(트레이스에서 로딩 때 읽힌 블록 전체를 읽는 예열)과 로딩 앞부분 예열(`load head prewarm`, 로딩이 먼저 읽는 블록을 읽는 예열)의 `prewarm done`·`prewarm cancelled` 줄 끝에 붙는 `, read A MiB in S s at normal I/O priority and B MiB in T s at low (K switches)` 는 우선순위별로 읽은 양과 바뀐 횟수입니다. 기록이 없는 게임의 예열과 보충에는 붙지 않습니다.
- `prewarm prepared in N s before the per-game reads [<사유>]: ...`, `<게임>: load head prewarm started` / `done: N MiB in S s` / `cancelled (<사유>) after N MiB in S s` / `interrupted (caller cancelled) after ...` / `skipped (<사유>)`: 게임별 읽기 전에 시간이 어디에 쓰였는지와 게임마다 로딩 앞부분 읽기가 한 일을 보여 줍니다(첫 줄은 준비가 5초 이상 걸렸을 때만 나옵니다).
- `<게임>: prewarm cancelled (...) (preempted by trigger prewarm)`, `<게임>: trigger prewarm waited N s for <게임>`: 런처가 예열을 시작해서, 같은 디스크에서 실행 중이던 다른 게임의 예열을 멈추고 런처가 요청한 예열을 먼저 처리했다는 뜻입니다. 두 번째 줄은 런처의 예열이 그래도 1초 이상 기다려야 했을 때 남습니다.
- `<게임>: device calibration stopped at the 5 s limit, sample discarded`: 예열 전의 짧은 디스크 속도 읽기가 5초를 넘게 걸려 그 표본을 버렸다는 뜻입니다.

**로그의 `stage stream` 과 `quick exit` 줄은 무슨 뜻인가요?**
게임이 시작될 때의 동작에서 나옵니다([게임 실행 중](AUTO_MODE.ko.md#6-게임-실행-중)).
- `<게임>: stage stream <exe> N MiB in S s (R MB/s, completed), yielded Y s`: 게임이 첫 실행 파일 뒤에 띄운 프로그램(`<exe>`)에, 그 단계가 처음 읽는 블록을 낮은 I/O 우선순위로 읽어 준 것입니다. `stopped, load boundary`, `stopped, cap`, `stopped, memory reserve`, `stopped, cancelled` 는 일찍 끝난 이유입니다. 실제 플레이에서 도움이 되는지는 재지 않았습니다.
- `<게임>: stage stream skipped (<exe>: <이유>)`: `cooldown N s`(같은 프로그램이 60초 안에 다시 뜸), `no blocks in the start list`, `no load evidence, ...`(새 프로세스가 로딩이라고 볼 만큼 읽지 않음), `another game started`, `disk yielded` 입니다.
- `<게임>: exited quickly (Ns)`: `auto.quick_exit_seconds` 보다 짧은 세션입니다. 서비스가 다음 점검에서 종료를 알아채므로 `N` 은 실제 실행보다 조금 깁니다.
- `<게임>: backing off for this run (quick exit N in a row, ...)`, `<게임>: start stream skipped (quick exit guard: backing off)`, `<게임>: auto trace skipped (quick exit guard: backing off)`: 짧은 종료가 이어지면 서비스가 다음 실행에서 한 번 부가 작업을 건너뛰는 실행입니다.
- `<게임>: quick exit N in a row (runs ...); backed-off run: ...; new kernel drivers since the last normal run: ...` 와 `<게임>: launched after the service backed off (Ns); ...`: 위의 질문을 보십시오.
- `DiskActivity: D: disk activity unavailable; optimization paused (<사유>)` 와 `DiskActivity: D: disk activity available again after N s (<사유>)`: 디스크 활동 성능 카운터에서 그 드라이브의 값을 한동안 읽지 못했다는 뜻입니다. 서비스는 같은 디스크 번호로 이어 읽고, 양보 판단은 최대 10초 동안 직전 값을 씁니다. 같은 드라이브는 10분에 한 쌍까지만 남기고 그 사이는 `short outage(s) merged` 로 합칩니다. 보일 수 있는 사유는 `instance_unmapped`, `counter_unavailable`, `value_invalid`, `sample_stalled` 입니다.

**로그의 `trace window ended` 줄은 무슨 뜻인가요?**
`<게임>: trace window ended, N reads, P target processes, L events lost so far` 는 기록 창이 닫힐 때마다 남습니다. `N` 은 그 창에서 저장한 읽기 수, `P` 는 창이 닫힐 때 살아 있던 게임 프로세스 수이며, `N` 이 0 인 추가 창은 아무것도 저장하지 못한 것입니다. `L` 은 트레이스 세션이 시작된 뒤 놓친 이벤트의 누적 수입니다. 세션이 멈출 때 남는 `trace session stopped: ... M reads dropped (name unresolved)` 는 어느 파일인지 알아내지 못한 읽기 수입니다. [자동 모드](AUTO_MODE.ko.md#2-읽기-기록트레이스)를 보십시오.
