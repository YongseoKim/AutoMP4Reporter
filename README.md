# AutoMP4Reporter

## 컴퓨터 사양

| 항목 | 최소 | 권장 |
| :--- | :--- | :--- |
| **OS** | Windows 10/11 64비트 (x64) | Windows 11 x64 |
| **GPU** | Vulkan을 지원하는 GPU, VRAM 6GB 이상 | Intel Arc, VRAM 8GB 이상 |
| **RAM** | 16GB | 32GB |
| **디스크 여유 공간** | 15GB | 20GB 이상 |
| **CPU** | 최신 멀티코어 | 6코어 이상 |
| **네트워크** | 처음 실행할 때 필요 (모델 약 7.7GB) | — |

### 3. 처음 사용할 때 자동으로 받는 파일

| 파일 | 크기 | 받는 시점 |
| :--- | :--- | :--- |
| **Whisper large-v3** | 약 2.95GB | 처음 전사할 때 (Text, Video 공통) |
| **Qwen2.5-3B-Instruct** | 약 2.0GB | 처음 글이나 자막을 작성할 때 |
| **Qwen2.5-VL-3B + projector** | 약 2.65GB | Video 편집에서 판단이 애매한 장면이 있을 때 |
| **llama.cpp Vulkan** | 약 31MB | Qwen을 처음 실행할 때 |
| **CLIP (ONNX)** | 약 150MB | Text 리포트에서 대표 이미지를 고를 때 |

모두 `%LocalAppData%\AutoMp4Reporter`에 저장됩니다.


### 1. MP4 파일 업로드
<img src="./img/11.png" width="500" alt="MP4 업로드 화면">

* **파일탐색기** 또는 **QR code** 중 한 가지 방법을 선택하여 MP4 영상을 업로드합니다.

---

### 2. 작업 모드 선택
<img src="./img/12.png" width="500" alt="작업 모드 선택 화면">

업로드 후 원하는 작업 모드를 선택합니다.
* **글 작성** = `Text Report`
* **영상 편집** = `Video Edit`

---

### 3-1. 글 작성 (`Text Report`) 진행
<img src="./img/13.png" width="500" alt="Text Report 설정 화면">

1. **Text Report**를 클릭합니다.
2. **Language**와 **Template**을 선택합니다.
3. **Create Text** 버튼을 클릭하여 결과를 생성합니다.

---

### 3-2. 영상 편집 (`Video Edit`) 진행
<img src="./img/14.png" width="500" alt="Video Edit 설정 화면">

1. **Video Edit**을 클릭합니다.
2. **Language**를 선택합니다.
3. **Prepare Edit** 버튼을 클릭하여 편집을 준비합니다.
