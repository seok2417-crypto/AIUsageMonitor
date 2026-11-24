# AIUsageMonitor 코드 리뷰 및 Claude 수정 인계

- 작성일: 2026-11-03 (한국 시간)
- 프로젝트: `E:\projects\AIUsageMonitor`
- 목적: 아래 결함을 Claude가 확인하고 수정할 수 있도록 재현 근거와 완료 조건을 전달한다.
- 리뷰 당시 앱 소스는 수정하지 않았다. 기존 테스트 실행 및 `artifacts/review-probe`의 별도 재현 프로그램만 사용했다.
- 이 폴더는 리뷰 시점에 Git 저장소로 인식되지 않았다. 커밋 기준 리뷰가 아니라 현재 파일 기준 리뷰다.

## Claude에게 요청하는 작업

1. 현재 코드와 적용되는 `AGENTS.md`를 확인하고 아래 4건을 다시 검증한다. 줄 번호는 변경될 수 있으므로 메서드 이름도 기준으로 삼는다.
2. 재현되는 결함을 수정하고 각 결함을 막는 회귀 테스트를 추가한다.
3. 기존 사용량 표시, 상태줄 원본 보존, 계정 분리, 요청 합치기, 백오프 및 Retry-After 정책을 유지한다.
4. 테스트 결과, 변경한 파일, 남은 제한을 보고한다. 재현되지 않는 항목은 그 근거를 설명한다.

이번 요청은 로컬 코드 수정과 검증을 위한 것이다. 실제 사용자 Claude 설정·로그인 파일 변경, 실제 토큰 갱신, 모델 요청, 배포·커밋·푸시는 이 문서의 검증에 필요하지 않다. 테스트는 임시 파일과 가짜 수집기/프로세스로 수행한다.

## 검증 결과와 범위

기존 테스트 실행:

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\dotnet'
$env:AIUSAGEMONITOR_DATA_DIR = Join-Path (Get-Location) 'artifacts\review-data'
dotnet test tests\AIUsageMonitor.Tests -c Release --no-restore --logger 'console;verbosity=minimal'
```

결과: **전체 93개, 통과 93개, 실패 0개, 건너뜀 0개**.

별도 재현 프로그램:

```powershell
dotnet run --project artifacts\review-probe\Probe.csproj -c Release
```

이 프로그램은 기존 Release 빌드 DLL을 참조한다. 따라서 수정 후에는 먼저 테스트 또는 빌드로 DLL을 갱신해야 한다. 임시 재현용이며 정식 회귀 테스트를 대신하지 않는다.

리뷰 시 출력:

```text
fallback regression: 95% -> 10%, success=True, older=True
keeper completion local refresh: auth=Refreshing
user edited executable: incorrectly linked=True, deleted=True
generated command: 'C:/Tools/AIUsageMonitor.exe' --statusline
```

실제 계정의 사용량 조회, OAuth 토큰 갱신, Claude CLI 숨김 세션 실행은 이번 리뷰에서 수행하지 않았다.

## 1. [P1] 사용자가 수정한 상태줄 명령이 연동 해제 시 삭제될 수 있음

### 위치

- `src/AIUsageMonitor.Core/ClaudeStatuslineLink.cs:70` — `IsLinked`
- 같은 파일 `:119` — `Unlink`
- `src/AIUsageMonitor/Services/StatuslineBridge.cs` — `ClaudeLinkService.ReadActive`, `Unlink`

### 원인과 재현

`IsLinked`는 유효한 `aiUsageMonitorLinkId`가 남아 있고 명령이 `CommandPath`로 해석되면, 실행 파일이 앱과 다른 파일이어도 연동 상태로 인정한다.

1. `ClaudeStatuslineLink.Link(null, @"C:\Tools\AIUsageMonitor.exe")`로 연동 설정을 만든다.
2. 식별자는 남기고 `statusLine.command`만 `'C:/Tools/custom.exe' --statusline`으로 바꾼다.
3. `IsLinked`가 `true`를 반환한다.
4. `Unlink(editedSettings, null)`이 사용자 상태줄을 삭제한다.

서비스 경로에서도 저장된 명령과 현재 명령이 다르면 `ReadActive`는 null을 반환하지만, 이후 Core `Unlink`가 연동 상태로 판단해 삭제할 수 있다.

기존 `Edited_command_is_preserved_even_when_the_link_id_property_remains` 테스트는 `my-own-statusline` 문자열만 사용한다. 다른 실행 파일이 동일한 `--statusline` 인수를 사용하는 경우는 검증하지 않는다.

### 수정 방향

- 식별자 존재만으로 현재 명령의 소유권을 판정하지 않는다.
- 현재 명령과 저장된 연동 명령, 실행 파일 경로를 검증하여 사용자가 바꾼 명령은 보존한다.
- 앱 실행 파일 이동·이름 변경 후 재연동, 기존 원본 복원 기능은 유지한다. 단순히 현재 실행 파일 경로만 비교하면 이 기능이 깨질 수 있으므로 주의한다.

### 완료 조건

- 다른 실행 파일의 `--statusline` 명령으로 바꾼 뒤 연동 해제해도 그 명령이 보존된다.
- 재연동 시 사용자 명령을 잃지 않는다.
- 정상 연동 해제, 앱 이동/이름 변경, 원래 상태줄 복원 관련 기존 테스트가 통과한다.

## 2. [P2] Claude 직접 조회 실패 시 더 오래된 상태줄 값으로 되돌아감

### 위치

- `src/AIUsageMonitor/Services/ClaudeCollector.cs:156–162` — 직접 조회 실패 후 상태줄 대체 결과 선택

### 원인과 재현

로컬 조회/백오프 분기에서는 `_lastDirectSuccess`와 상태줄 기록의 시각을 비교하지만, 새 직접 조회가 실패한 직후에는 `fromBridge.Success`만 검사해 상태줄 결과를 반환한다.

1. 직접 조회로 현재 시각의 사용률 95%를 받는다.
2. 상태줄에는 같은 계정의 5분 전 사용률 10%가 남아 있다.
3. 다음 직접 조회가 네트워크 오류로 실패한다.
4. 10%의 과거 상태줄 기록을 성공 결과로 반환한다.

별도 재현 프로그램에서 `95% -> 10%, success=True, older=True`를 확인했다. 이 정도로 최근인 상태줄 기록은 오래됨 기준(30분)에도 걸리지 않아 정상처럼 보일 수 있다.

### 수정 방향

- 같은 계정의 마지막 직접 조회 성공값과 상태줄 기록 중 최신 관측값을 선택한다.
- 상태줄에 구간별로 서로 다른 관측 시각이 있을 수 있으므로, 제공자 전체 최대 시각만 보고 모든 구간이 최신이라고 가정하지 않는다.
- 원격 조회 실패 상태와 마지막 정상 데이터의 신선도를 구분해서 표시한다.
- 상태줄 대체 성공이 원격 백오프 또는 Retry-After를 지우지 않게 한다.
- 계정 변경 시 이전 계정의 `_lastDirectSuccess`를 재사용하지 않도록 검증한다.

### 완료 조건

- 최신 직접 조회 95% + 과거 상태줄 10% + 원격 실패 조건에서 10%로 되돌아가지 않는다.
- 상태줄이 더 최신이면 그 값을 사용할 수 있다.
- 다른 계정의 값이 섞이지 않는다.
- 대체 데이터 표시 중에도 원격 요청 재시도 시각을 지킨다.

## 3. [P2] Git Bash가 없는 Windows에서 생성된 상태줄 명령이 실행되지 않음

### 위치

- `src/AIUsageMonitor.Core/ClaudeStatuslineLink.cs:21` — `BuildCommand`

### 원인과 재현

생성되는 명령:

```text
'C:/Tools/AIUsageMonitor.exe' --statusline
```

Bash에서는 실행 명령이지만 PowerShell에서는 따옴표로 감싼 경로가 문자열 식이 된다. PowerShell 파서로 다음 오류를 확인했다.

```text
UnexpectedToken: Unexpected token 'statusline' in expression or statement.
OperatorRequiresVariableOrProperty: The '--' operator works only on variables or on properties.
```

**공백 없는 경로에서도 발생한다.** `docs/DECISIONS.md` 8절의 공백 없는 경로는 두 셸에서 동작한다는 설명도 수정이 필요하다.

공식 Claude Code 문서는 Windows에서 Git Bash가 있으면 Bash, 없으면 PowerShell로 상태줄 명령을 실행한다고 설명한다.

### 수정 방향

- 실제 실행 셸에 맞는 명령을 생성하거나, 두 셸에서 안전하게 호출할 수 있는 래퍼를 사용한다.
- PowerShell 호출 연산자 `&`를 그대로 추가하면 Bash 호환성이 깨질 수 있으므로 양쪽을 검증한다.
- 경로의 공백, 작은따옴표, `$`, 백틱 등 기존 셸 확장 방지 요구를 유지한다.
- 명령 형식 변경에 따라 `CommandPath`, `IsOurCommand`, 이전 연동 인식/이동/해제 로직도 검토한다.

### 완료 조건

- Git Bash 없는 환경을 가정한 실제 PowerShell 실행 테스트가 통과한다.
- Git Bash 경로도 통과한다. 설치 여부를 바꾸는 대신 셸 탐색 의존성을 주입하거나 테스트에서 직접 셸을 지정한다.
- 공백과 특수문자를 포함한 경로가 올바르게 전달되고, 명령 치환이 실행되지 않는다.
- 테스트용 실행 파일/스크립트로 `--statusline` 인수와 stdin 전달을 검증한다.

## 4. [P2] Claude 토큰 자동 연장 완료 이벤트가 인증 상태를 재확인하지 않음

### 위치

- `src/AIUsageMonitor/Services/ClaudeCollector.cs:49` — `AttemptFinished`를 `DataMayHaveChanged`로 전달
- `src/AIUsageMonitor/Services/UsageMonitor.cs:175–178` — 모든 Claude 이벤트를 `localOnly: true`로 처리
- `src/AIUsageMonitor/Services/ClaudeCollector.cs:134–142`, `171–178` — 로컬 분기와 인증 상태 갱신
- `src/AIUsageMonitor/App.xaml.cs` — `CheckClaudeAuth`

### 원인과 영향

직접 조회가 인증 오류로 실패할 때 토큰 연장 세션이 실행 중이면 `DirectAuthState`는 `Refreshing`이 된다. 이후 연장 완료 이벤트는 일반 상태줄 변경과 같은 경로로 전달되어 로컬 파일만 조회한다. 이 분기는 `UpdateAuthentication`을 호출하지 않는다.

따라서 연장이 끝나도 인증 상태가 `Refreshing`으로 남아 성공 확인이나 실패 알림이 다음 직접 조회까지 지연될 수 있다. 원격 백오프가 길어졌다면 지연도 길어진다. 영구적으로 멈춘다는 의미는 아니다.

별도 재현 프로그램은 `Refreshing` 상태에서 로컬 조회를 수행해 상태가 그대로 남는 것을 확인했다. 실제 토큰 만료/연장 전체 흐름을 실행한 검증은 아니다.

### 수정 방향

- 상태줄 파일 변경과 인증 연장 완료 이벤트를 구분한다.
- 연장 완료 후 자격 증명의 변경과 연장 결과를 확인하고, 필요한 원격 재조회와 인증 상태 갱신을 예약한다.
- 이 이벤트가 429의 Retry-After를 우회하는 경로가 되지 않게 한다.
- 이미 요청이 진행 중이면 후속 확인을 합치되 잃어버리지 않는다.

### 완료 조건

- 가짜 keeper/자격 증명/수집기로 연장 성공·실패를 각각 검증한다.
- 완료 뒤 `Refreshing`이 불필요하게 유지되지 않는다.
- 실패 알림은 적절한 시점에 한 번만 나오고, 성공하면 알림 재무장이 가능하다.
- 일반 상태줄 변경 이벤트는 원격 조회를 매번 유발하지 않는다.
- 동시 요청 합치기와 Retry-After 정책이 유지된다.

## 사용량 조회 구조에 대한 검토

### Codex: 공식 App Server 유지 권장

현재 `codex app-server`를 모니터 전용으로 실행하고 다음 순서로 조회한다.

```text
initialize → initialized → account/read → account/rateLimits/read
```

공식 문서에 있는 인터페이스다. `rateLimitsByLimitId`의 여러 버킷, 기간 길이, 초기화 시각을 사용하는 현재 방향은 적절하다. 사용량 조회를 위해 `turn/start`로 모델에 질문할 필요가 없다.

선택적 개선으로 토큰 활동 이력이 필요하면 `account/usage/read`를 검토할 수 있다. 구독 한도 퍼센트와 다른 지표이므로 별도 표시해야 하며, 설치된 CLI 버전의 지원 여부를 확인해야 한다. 이번 결함 수정의 필수 범위는 아니다.

### Claude: 상태줄을 기본으로, 직접 조회는 선택 기능으로 유지

- 공식 상태줄 JSON의 `rate_limits`를 읽는 기본 방식은 적절하다.
- 상태줄은 세션 첫 API 응답 이후 데이터를 제공하며 구간이 독립적으로 빠질 수 있다. 유휴 중 실시간 조회로 설명하면 안 된다.
- 직접 조회는 현재 `GET https://api.anthropic.com/api/oauth/usage`와 Claude Code OAuth 토큰을 사용한다. 프로젝트는 이 경로를 공개 문서화되지 않은 실험적 인터페이스로 취급한다. 이번 리뷰는 이 경로에 대한 공식 지원 보장을 확인한 것이 아니다.
- 토큰 연장은 단순 GET과 별도로 숨김 Claude Code 세션을 실행한다. 안정성·부수 동작은 실제 CLI에 의존하므로 문서와 UI에서 이 동작을 명확하게 설명한다. 실제 갱신 검증 결과를 이번 단위 테스트 결과와 혼동하지 않는다.

### 참고 문서

- OpenAI 공식 App Server: https://learn.chatgpt.com/docs/app-server
- Claude Code 공식 상태줄 문서: https://code.claude.com/docs/en/statusline

위 문서는 리뷰 시점에 열어 확인했다. 구현 시 현재 문서 및 로컬 CLI 스키마와 다시 대조한다.

## 수정 후 최종 보고 형식

1. 4건 각각의 수정 여부와 핵심 변경.
2. 추가한 회귀 테스트와 기존 테스트 실행 결과.
3. 실제 서비스 호출 없이 검증한 범위와 실계정 검증이 남은 범위.
4. 갱신한 문서와 남은 알려진 제한.

`docs/IMPLEMENTATION_STATUS.md`와 `docs/DECISIONS.md`는 과거 기록과 현재 설명이 섞여 있다. 과거 실측 기록은 보존하되 현재 동작과 다른 설명, 테스트 개수, 미검증 자동 연장 관련 상태를 구분해서 갱신한다.
