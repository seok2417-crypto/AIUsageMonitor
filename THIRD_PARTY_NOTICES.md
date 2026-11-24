# 제3자 고지 (Third-party notices)

AIUsageMonitor는 외부 오픈소스 코드를 복사하거나 포함하지 않습니다. 실행 파일에는 다음 런타임이 포함됩니다.

## .NET Runtime / Windows Desktop Runtime (WPF, Windows Forms)

- 저작권: .NET Foundation and Contributors
- 라이선스: MIT License — https://github.com/dotnet/runtime/blob/main/LICENSE.TXT, https://github.com/dotnet/wpf/blob/main/LICENSE.TXT, https://github.com/dotnet/winforms/blob/main/LICENSE.TXT
- 포함된 런타임의 세부 제3자 고지: https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT

## 참고만 한 자료 (코드 미포함)

- CodexBar (https://github.com/steipete/CodexBar) — 제공자별 한도 구간·캐시·초기화 처리 방식을 설계 참고로만 검토했습니다.
- ccusage (https://github.com/ccusage/ccusage) — 로컬 기록과 구독 한도가 다르다는 점을 참고했습니다. 의존성으로 포함하지 않았습니다.
- ansonliam/AIUsageMonitor (https://github.com/ansonliam/AIUsageMonitor) — 이름이 같은 별개 프로젝트이며 코드를 사용하지 않았습니다.

## 연결하는 외부 프로그램

- Codex(OpenAI)의 `codex app-server`를 사용자 PC에 설치된 그대로 실행해 공식 프로토콜로 통신합니다. Codex 자체는 이 프로그램에 포함되지 않습니다.
- Claude Code(Anthropic)의 상태줄(statusLine) 기능으로 전달되는 데이터를 기록합니다. Claude Code 자체는 이 프로그램에 포함되지 않습니다.
