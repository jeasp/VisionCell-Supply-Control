# VisionCell

WPF 기반 제품 자동 측정 계측장비 제어시스템입니다. 7명이 함께 만든 팀 프로젝트이고, 이 저장소에는 제가 맡은 공급부 로봇팔, 공급부 카메라(CAM1), 공급 상세 UI, AI 도우미 코드와 직접 만든 로봇팔 티칭 보조 프로그램만 올렸습니다.

![C#](https://img.shields.io/badge/C%23-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![WPF](https://img.shields.io/badge/WPF-68217A?style=flat-square)
![OpenCV](https://img.shields.io/badge/OpenCV-5C3EE8?style=flat-square&logo=opencv&logoColor=white)
![Arduino](https://img.shields.io/badge/Arduino-00878F?style=flat-square&logo=arduino&logoColor=white)
![Raspberry Pi](https://img.shields.io/badge/Raspberry%20Pi-A22846?style=flat-square&logo=raspberrypi&logoColor=white)
![Python](https://img.shields.io/badge/Python-3776AB?style=flat-square&logo=python&logoColor=white)
![Ollama](https://img.shields.io/badge/Ollama-000000?style=flat-square&logo=ollama&logoColor=white)

<p align="center">
  <img src="docs/images/line.png" width="300" alt="공급부부터 AGV까지 이어지는 전체 장비를 위에서 찍은 사진">
</p>

## 프로젝트 소개

- 기간: 2026.11.12 ~ 2026.12.17
- 인원: 7명
- 역할: 부팀장, 공급부 담당

기어 공급, 외관·높이 검사, 불량 배출, 팔레트 적재, AGV 이송으로 이어지는 제품 자동 측정 라인을 WPF 프로그램 하나로 제어합니다.
카메라로 검출한 기어를 로봇팔이 투입하면 톱니 수, 구멍 지름, 이물질, QR, 높이를 검사해 양품은 팔레트에 적재하고 불량품은 따로 배출합니다. 팔레트가 가득 차면 AGV가 빈 팔레트로 교체하고, 작업 이벤트와 알람, 검사 사진은 중앙 서버에 기록합니다.

<p align="center">
  <img src="docs/images/main-ui.png" width="720" alt="VisionCell 메인 화면. CAM1 공급부, CAM2 검사, CAM3 적재 영상과 실시간 판정 이력">
</p>

## 시스템 구조

공급부는 작업자 PC, Raspberry Pi, Arduino Uno로 나뉩니다. Raspberry Pi는 제어(TCP)와 영상(HTTP)을 각각 따로 열어, 영상 쪽 오류가 로봇팔 제어 연결에 영향을 주지 않도록 했습니다.

![작업자 PC의 VisionCell이 Raspberry Pi로 TCP 제어 명령을 보내면 USB 시리얼로 Arduino Uno에 전달되어 로봇팔과 실린더를 움직입니다. CAM1 영상은 HTTP로 PC에 돌아오고, 투입구 IR 센서는 Arduino가 읽습니다.](docs/images/supply-system.svg)

| 구간 | 방식 | 용도 |
|---|---|---|
| 작업자 PC → Raspberry Pi | Wi-Fi · TCP (8775) | 로봇팔 이동, 실린더, 상태 조회 |
| Raspberry Pi → 작업자 PC | Wi-Fi · HTTP (8776) | CAM1 최신 프레임 (`/frame.jpg`) |
| Raspberry Pi → Arduino Uno | USB 시리얼 (115200) | 서보 6축, 실린더 명령과 응답 |
| 작업자 PC → 중앙 서버 | HTTP | 공급 결과, 상태, 알람 기록 |

## 맡은 부분

### 공급부 카메라 좌표 보정과 기어 검출

작업대 네 모서리의 빨간 스티커를 HSV 색상 범위로 찾고, 원근 변환으로 작업대 영상을 티칭 당시의 기준 영상에 맞춥니다.
보정한 영상에서 밝기 180 이상인 부분을 묶어 흰 기어 후보를 찾습니다. CAM1의 기본 면적 범위는 3,500–8,000픽셀입니다. 공급부에서는 채움률이 0.50–0.75이고 가로·세로·두 대각선 중 가장 짧은 폭을 가장 긴 폭으로 나눈 값이 0.85 이상인 후보를 남깁니다. 검사 영역 경계에 걸린 후보를 빼고, 로봇팔 기준점에서 가까운 순서로 주변 여유 공간과 집기 경로를 확인합니다.

### 공급부 로봇팔 보간과 구동 제어

직접 티칭한 42개 위치를 들로네(Delaunay) 삼각분할로 나누고 기어 중심이 들어 있는 삼각형을 찾습니다. 기어 중심과 세 꼭짓점을 이으면 작은 삼각형 세 개가 생깁니다. 각 꼭짓점의 가중치는 그 반대편 작은 삼각형이 전체 면적에서 차지하는 비율입니다. 이 가중치로 세 위치에 저장한 M1–M5의 펄스 폭을 축별로 보간합니다.
잡기 → 들어 올리기 → 중간 위치 → 내려놓기 순서로 움직이고, 투입구 IR 센서가 기어를 감지하면 실린더로 밀어 넣습니다.
Arduino에서는 이동 구간을 가속 20%, 등속 60%, 감속 20%로 나눠 서보 명령을 만듭니다. 통신이 1.2초 이상 끊기면 이동과 실린더 동작을 멈추고 마지막 자세 명령을 유지합니다.

<p align="center">
  <img src="docs/images/supply-arm.png" width="380" alt="공급부 로봇팔과 CAM1 카메라, 작업대 위 기어">
</p>

### 공급 상세 UI와 서버 연동

CAM1 실시간 영상에 다음에 집을 기어와 좌표를 표시하고, 로봇팔·카메라 연결 상태, 투입구·실린더 상태, 현재 동작을 한 화면에 모았습니다.
기어별 시작·실린더 시작·종료 시각과 중단 원인을 기록하고, 공급 결과·상태·알람은 PC에 먼저 저장한 뒤 중앙 서버로 보냅니다.

| 공급 중 | 정지 후 공급 기록 |
|---|---|
| <img src="docs/images/supply-ui.png" width="420" alt="공급 상세 화면. 실시간 공급 영상과 로봇팔 상태"> | <img src="docs/images/supply-ui-stopped.png" width="420" alt="정지된 공급 상세 화면과 이번 실행의 공급 기록"> |

### 로봇팔 티칭 보조 프로그램

로봇팔 자세를 하나씩 맞추고 기록하는 티칭 작업을 편하게 하려고 따로 만든 프로그램입니다. 6축 조그와 자세 저장 기능이 있습니다.
기어 위치 42곳의 집기·경유·내려놓기 자세를 JSON으로 저장해, 공급 프로그램이 바로 불러와 보간에 씁니다.

<p align="center">
  <img src="docs/images/teaching.png" width="620" alt="로봇팔 티칭 프로그램. 카메라 영상 위 티칭 위치와 모터 조그, 자세 목록">
</p>

### 로컬 LLM AI 도우미

로컬 Ollama(qwen3 4B)로 장비 상태, 오류 이력, 생산 수량을 묻고 답하고, 오늘 작업일보를 만들어 줍니다.
질문 키워드로 조회 주제를 정한 뒤 PC 기록, SQLite, 서버 데이터로 사실 표를 먼저 계산하고, LLM은 그 사실로 설명 문장만 만듭니다.
제어 요청은 모델을 부르지 않고 거절하고, 답변에서 사실 표에 없는 숫자는 `[미확인 수치]`로 가립니다.

| 질문·답변 | 오늘 작업일보 |
|---|---|
| <img src="docs/images/assistant.png" width="420" alt="메인 화면 오른쪽 AI 도우미 질문과 답변"> | <img src="docs/images/daily-report.png" width="300" alt="AI 도우미가 만든 오늘 작업일보"> |

## 문제 해결

### 카메라 위치가 달라질 때의 좌표 보정
- **문제**　고정한 카메라의 위치가 틀어지면 같은 자리에 있는 기어도 화면에서 다른 좌표로 검출됩니다.
- **해결**　네 스티커의 중심을 기준 위치에 맞춘 영상에서 기어를 찾습니다. 네 점을 모두 확인할 수 없으면 새 기어를 집지 않고 기다립니다.

### 로봇팔 이동 중 떨림
- **문제**: 티칭 자세 사이를 이동할 때 로봇팔이 덜덜 떨리고 동작이 불안정함
- **해결**: 이동을 가속 20%, 등속 60%, 감속 20%로 나눈 사다리꼴 속도로 제어해 천천히 출발하고 천천히 멈추도록 변경

### 투입구에서 기어가 감지되지 않을 때
- **문제**　기어가 투입구에 오지 않으면 센서 신호를 계속 기다리면서 공급이 멈췄습니다.
- **해결**　연속 운전 중 팔이 복귀한 뒤 최대 3초를 기다립니다. 투입이 확인되지 않으면 미감지로 기록하고 기어를 다시 찾습니다. 3회 연속 미감지되면 알람을 띄우고 공급을 멈춥니다. 투입구 신호만으로는 처음부터 집지 못했는지 이송 중에 놓쳤는지 구분할 수 없습니다.

### AI 도우미의 근거 없는 답변
- **문제**: LLM에 데이터를 그대로 주고 답하게 하면 없는 숫자를 지어내거나 기록에 없는 원인을 단정함
- **해결**: 프로그램이 사실 표를 먼저 계산하고 LLM은 그 사실로 설명 문장만 만들도록 변경. 사실 표에 없는 숫자는 `[미확인 수치]`로, 오류 기록에 근거 없는 원인 문장은 가림

## 파일 구성

```
src/
├── VisionCell.Supply/           # 공급 동작 순서, CAM1 영상·보정, 공급 상세 UI
├── Teaching.Core/               # 모터 통신, 흰 기어 검출, 42점 보간
├── VisionCell.Wpf/
│   ├── Assistant/               # AI 도우미 (사실 표, Ollama 연동, 작업일보)
│   ├── SupplyArm/               # 메인 프로그램의 공급부 연결·패널
│   ├── Cam1EventOutbox.cs       # 공급 기록 PC 저장 후 서버 전송
│   └── CentralServerClient.Cam1.cs
├── arduino/TeachingUno/         # 서보 사다리꼴 가감속, 실린더, IR 센서, 통신 끊김 정지
└── raspberry_pi/relay.py        # 제어(TCP)·영상(HTTP) 중계
teaching/
├── Teaching.App/                # 로봇팔 티칭 보조 프로그램 (WPF)
└── Teaching.Core/               # 티칭 프로그램용 Core
```

`src/VisionCell.Supply`는 `src/Teaching.Core`를 참조해 빌드됩니다.
`src/VisionCell.Wpf`는 팀원들과 같이 쓰던 메인 프로그램에서 제가 맡은 파일만 옮겨 온 것이라 이것만으로는 빌드되지 않습니다.
`teaching/`은 따로 만든 도구라 공급 프로그램과 `Teaching.Core` 버전이 달라서, 티칭 프로그램에서 쓰는 버전을 같이 넣었습니다. 시뮬레이터 실행 파일은 올리지 않아 그대로는 빌드되지 않습니다.

사용 기술: C#, .NET 8, WPF, OpenCvSharp, Python, OpenCV, Raspberry Pi, Arduino Uno, Ollama, SQLite

시연 영상: https://youtu.be/eE5P6IV59MQ
