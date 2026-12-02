# 제3자 고지 (Third-party notices)

AIUsageMonitor에 포함된 런타임, 라이브러리 및 차용한 로직의 고지입니다.

## .NET Runtime / Windows Desktop Runtime (WPF, Windows Forms)

- 저작권: .NET Foundation and Contributors
- 라이선스: MIT License — https://github.com/dotnet/runtime/blob/main/LICENSE.TXT, https://github.com/dotnet/wpf/blob/main/LICENSE.TXT, https://github.com/dotnet/winforms/blob/main/LICENSE.TXT
- 포함된 런타임의 세부 제3자 고지: https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT

## 참고만 한 자료 (코드 미포함)

- CodexBar (https://github.com/steipete/CodexBar) — 제공자별 한도 구간·캐시·초기화 처리 방식을 설계 참고로만 검토했습니다.
- ansonliam/AIUsageMonitor (https://github.com/ansonliam/AIUsageMonitor) — 이름이 같은 별개 프로젝트이며 코드를 사용하지 않았습니다.

## 연결하는 외부 프로그램

- Codex(OpenAI)의 `codex app-server`를 사용자 PC에 설치된 그대로 실행해 공식 프로토콜로 통신합니다. Codex 자체는 이 프로그램에 포함되지 않습니다.
- Claude Code(Anthropic)의 상태줄(statusLine) 기능으로 전달되는 데이터를 기록합니다. Claude Code 자체는 이 프로그램에 포함되지 않습니다.
- Antigravity CLI(Google)의 `agy --print /usage`를 사용자 PC에 설치된 그대로 실행해 사용량을 조회합니다. Antigravity CLI 자체는 이 프로그램에 포함되지 않습니다.

## ccusage / ZstdSharp.Port

- [ccusage](https://github.com/ccusage/ccusage)의 Codex 사용량·분기 재생 및 Claude Code 중복 제거 규칙 일부를 C#으로 옮겼습니다. Windows 빌드는 ccusage 실행 파일에 의존하지 않습니다.
- [ZstdSharp.Port 0.8.8](https://www.nuget.org/packages/ZstdSharp.Port/0.8.8)은 Codex의 Zstandard 압축 로그를 읽는 데 사용합니다.

### ccusage

MIT License

Copyright (c) 2025 ryoppippi

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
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

### ZstdSharp.Port

MIT License

Copyright (c) 2021 Oleg Stepanischev

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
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
