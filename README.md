# AIUsageMonitor

Codex, Claude, Antigravity의 **구독 사용 한도(사용률)와 초기화 시각**을 한 화면과 시스템 트레이에서 확인하는 Windows 프로그램입니다. Codex, Claude Code, Antigravity의 **로컬 토큰 사용량**도 집계합니다.

![대시보드 시뮬레이션](docs/screenshots/devsim-high-usage-light.png)

## 실행

1. `dist\AIUsageMonitor.exe`를 실행합니다(설치·관리자 권한·.NET 설치 불필요). 원하는 폴더로 옮겨도 됩니다.
   - 처음 실행 시 Windows SmartScreen이 “알 수 없는 게시자”를 표시할 수 있습니다(코드 서명 없음). “추가 정보 → 실행”을 누르세요.
   - ZIP 배포본: `dist\AIUsageMonitor-win-x64.zip`
2. 대시보드가 열리고 작업표시줄 알림 영역에 아이콘이 생깁니다.

## 연결 방법

### Codex
- Codex 앱(또는 Codex CLI)이 설치되어 있고 **ChatGPT 계정으로 로그인**되어 있으면 자동으로 연결됩니다.
- 이 프로그램은 Codex의 공식 App Server를 모니터 전용으로 하나 실행해 계정 한도만 읽습니다. 사용 중인 Codex 작업이나 로그인 정보는 건드리지 않습니다.
- API 키로 로그인한 경우 구독 한도가 없으므로 “미지원”으로 표시됩니다.

### Claude
- 대시보드의 Claude 카드 또는 **설정 → Claude 연결 → “Claude 연동하기”**를 누릅니다.
  - Claude Code 설정(`~/.claude/settings.json`)의 상태줄(statusLine) 항목에 이 프로그램을 연결합니다. 변경 전에 백업하고, 기존 상태줄이 있으면 그 표시를 그대로 유지합니다.
- 그다음 **터미널에서 Claude Code(`claude`)를 사용**하면 응답할 때마다 공식 제공되는 5시간·주간 한도가 기록되어 표시됩니다.
- 알아 둘 점
  - Claude Code를 사용하지 않는 동안에는 새 값이 생기지 않습니다. 30분이 지나면 “오래된 정보”로 표시됩니다.
  - Claude 데스크톱 앱의 Code 탭에서만 사용하는 경우 상태줄이 실행되지 않아 값이 들어오지 않을 수 있습니다.
  - Pro/Max 구독에서만 한도 정보가 제공됩니다.
- 연동 해제: 설정 → “연동 해제”. 원래 상태줄 설정으로 복원합니다. 프로그램 파일을 옮긴 경우 “다시 연동하기”를 눌러 주세요.
- (선택, 실험적) **Claude 계정 직접 조회**: Claude Code CLI에 로그인(`claude` 실행 후 `/login`)한 경우, 켜 두면 데스크톱 앱만 쓸 때도 2~5분마다 갱신합니다. 공개 문서화되지 않은 경로라 예고 없이 동작하지 않을 수 있어 기본으로 꺼져 있습니다.
  - 갱신 토큰이 유효하면 Claude Code가 백그라운드에서 액세스 토큰을 갱신할 수 있습니다.
  - 세션이 끝나면 대시보드의 **Claude 다시 로그인**을 누르고 브라우저에서 인증합니다. 새 로그인이 저장되면 자동으로 조회를 재개합니다.

### Antigravity

- Antigravity CLI(`agy`) 1.1.11 이상을 설치하고 터미널에서 로그인한 뒤 **설정 → 표시할 서비스 → Antigravity**를 켭니다. 기본값은 꺼짐입니다.
- 공식 `/usage` 명령의 JSON 출력에서 모델 그룹별 5시간·주간 한도를 읽습니다. Gemini와 Claude·GPT 그룹의 사용량과 초기화 시각을 각각 표시합니다.

## 기본 동작

- **대시보드**: 제공자별 기간 한도의 사용률(큰 숫자와 막대), 잔여율, 초기화 시각과 남은 시간, 마지막 확인 시각과 상태. 아래에 가까운 초기화 순서.
- **트레이 아이콘**: 왼쪽 클릭 = 요약 팝업 열기/닫기(Esc 또는 바깥 클릭으로 닫힘), 오른쪽 클릭 = 대시보드 열기 / 새로고침 / 설정 / 종료. 마우스를 올리면 요약 툴팁.
- **자동 갱신**은 Codex와 Antigravity 모두 창이 보일 때 1분, 트레이 대기 중 3분 간격입니다. Antigravity는 CLI·IDE·Orca의 대화 파일 변경을 감지하면 마지막 한도 조회로부터 최소 30초 간격을 두고 다음 확인을 앞당깁니다. 새 세션 폴더는 다음 한도 조회 때 감시 대상에 추가됩니다. 새로고침 버튼, `F5`, `Ctrl+R`로 수동 확인할 수 있습니다.
- **알림**: 구간별 사용률 80%·95%에서 한 번씩, 높은 사용률을 알렸던 구간이 새 데이터로 초기화가 확인되면 한 번. 알림을 누르면 대시보드가 열립니다. 설정 → 알림에서 끌 수 있습니다.
- **설정**: 테마(시스템/밝게/어둡게), 표시할 서비스, Windows 로그인 시 자동 시작(기본 꺼짐).
- 초기화 예정 시각이 지나도 새 값을 확인하기 전에는 0%로 바꾸지 않고 “초기화 확인 중”으로 표시합니다. 연결이 실패하면 마지막으로 받은 값을 “마지막 확인값”으로 표시합니다.
- 서비스별로 제공된 사용 한도를 표시합니다.

## 토큰 통계

- 좌측 **토큰 통계**에서 오늘·이번 주·이번 달·전체 기록을 확인합니다. 주는 월요일에 시작하며 날짜는 PC 시간대를 따릅니다.
- 모델별 비중과 일반 입력, 출력, 캐시 읽기 및 쓰기 토큰을 표시합니다. 모델을 확인할 수 없는 기록은 **모델 미확인**으로 표시합니다.
- 처음 화면을 열 때 Codex의 활성·보관 세션(Zstandard 압축 포함), Claude Code의 프로젝트 기록, Antigravity 대화 기록을 읽습니다. 화면을 열어 두면 30초마다 새 파일과 변경된 파일을 확인합니다.
- Antigravity는 `%USERPROFILE%\.gemini\antigravity-cli\brain`, `%USERPROFILE%\.gemini\antigravity\brain`, `%APPDATA%\orca\agy-sessions\*\brain`에서 각 대화의 `.system_generated\logs\transcript.jsonl`을 읽습니다. 같은 대화의 같은 응답 단계가 여러 경로에 있으면 토큰 합계가 가장 큰 값 한 건만 반영합니다.
- 1.4.5에서 처음 통계를 열면 로컬 색인을 다시 만듭니다. 이후 기존 기록 폴더를 읽을 수 없으면 이전 집계를 유지하고 읽기 실패를 표시합니다. 폴더를 정상적으로 읽을 수 있게 되면 삭제된 파일도 집계에서 빠집니다.
- 집계 범위는 이 PC에서 읽을 수 있는 세션 기록입니다. 앱 데이터 폴더의 `token-usage-index.json`에는 파일 식별용 해시, 모델명, 시각과 토큰 카운터를 저장합니다. 대화 본문은 저장하지 않으며 토큰 집계는 네트워크를 사용하지 않습니다.

## 종료

- 창의 닫기(X)는 **트레이로 최소화**입니다(백그라운드에서 계속 확인).
- 완전히 끄려면 트레이 아이콘 오른쪽 클릭 → **종료**(또는 설정 → 프로그램 종료). 함께 실행한 Codex 보조 프로세스도 정리됩니다.

## 데이터와 개인정보

- 저장 위치: `%LOCALAPPDATA%\AIUsageMonitor` (설정, 마지막 정상 값, 알림 상태, 로그, Claude 설정 백업)
- 인증 토큰·쿠키·대화 내용은 저장하거나 로그에 남기지 않습니다. 이메일은 화면에서 가려서 표시합니다.
- Codex와 Antigravity는 설치된 공식 클라이언트를 통해 한도를 조회합니다. Claude 직접 조회를 켜면 Anthropic에 한도 조회를 요청합니다. 한도 확인에 모델 프롬프트를 보내지 않습니다.

## 문제 해결

| 증상 | 해결 |
|---|---|
| Codex “설치 필요” | Codex 앱 또는 Codex CLI를 설치합니다. |
| Codex “로그인 필요” | Codex 앱에서 ChatGPT 계정으로 다시 로그인합니다. |
| Claude “연결 필요” | 설정에서 “Claude 연동하기”를 누릅니다. |
| Claude “Claude Code 응답을 기다리는 중” | 터미널에서 Claude Code로 아무 작업이나 해서 응답을 한 번 받습니다. |
| Claude 값이 오래됨 | 정상입니다. Claude Code를 다시 사용하면 갱신됩니다. |
| Claude 설정을 원래대로 돌리고 싶음 | 설정 → “연동 해제”. 백업은 `%LOCALAPPDATA%\AIUsageMonitor\backups`에 있습니다. |
| 트레이 아이콘이 안 보임 | 작업표시줄의 숨겨진 아이콘(^)을 확인하거나 작업표시줄 설정에서 표시하도록 바꿉니다. |
| 문제 진단 | `%LOCALAPPDATA%\AIUsageMonitor\logs\app.log`(최대 1MB×2, 토큰·이메일 제거) |

## 개발

- 요구 사항: .NET 10 SDK, Windows
- 빌드·테스트·배포: `powershell -ExecutionPolicy Bypass -File build.ps1` → `dist\`
- 구조: `src/AIUsageMonitor.Core`(모델·파서·상태·알림 판단), `src/AIUsageMonitor`(WPF 앱), `tests/AIUsageMonitor.Tests`(xUnit)
- 검증용 옵션: `--dev-sim normal|high|errors|empty`(개발용 시뮬레이션, 화면에 표시됨), `--screenshot <폴더>`, `--dev-stress <횟수>`, `--background`
- 문서: [결정 기록](docs/DECISIONS.md), [검증 기록](docs/VALIDATION.md), [구현 상태](docs/IMPLEMENTATION_STATUS.md), [제3자 고지](THIRD_PARTY_NOTICES.md)
