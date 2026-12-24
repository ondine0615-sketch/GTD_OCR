# 사용한 모델과 라이브러리

## 모델
| 파일 | 원본 | 바꾼 점 | 라이선스 |
|---|---|---|---|
| `hymt2-1.8b-student*.gguf` (번역) | [tencent/Hy-MT2-1.8B](https://huggingface.co/tencent/Hy-MT2-1.8B) | [hell0ks/ja-ko-vn-12b-v2](https://huggingface.co/hell0ks/ja-ko-vn-12b-v2)(Gemma 3 기반)가 만든 번역으로 추가 학습, GGUF 변환 | Apache 2.0 + [Gemma 이용 약관](https://gemma.ai/resources/terms/) |
| `manga/detector` (말풍선 찾기) | [ogkalu/comic-text-and-bubble-detector](https://huggingface.co/ogkalu/comic-text-and-bubble-detector) | ONNX | Apache 2.0 |
| `manga/ocr` (글자 읽기, 1.0.0용) | [l0wgear/manga-ocr-2025-onnx](https://huggingface.co/l0wgear/manga-ocr-2025-onnx), [jzhang533/manga-ocr-base-2025](https://huggingface.co/jzhang533/manga-ocr-base-2025), [kha-white/manga-ocr](https://github.com/kha-white/manga-ocr) | 디코더에 글자 번호 출력 추가 | manga-ocr-base: Apache 2.0 |
| `manga/ocr2` (글자 읽기) | 위 `manga/ocr` | [Manga109-s](http://www.manga109.org/)와 직접 그린 문장으로 추가 학습 | 위와 같음 |

번역 모델의 이용 조건은 [MODEL_LICENSE.txt](MODEL_LICENSE.txt)에 있습니다. Gemma 약관의 사용 제한은 이 모델을 쓰거나 다시 배포하는 모든 사람에게 적용됩니다.

## 라이브러리와 데이터
- [llama.cpp](https://github.com/ggml-org/llama.cpp): MIT (`LICENSE-llama.cpp.txt`)
- [ONNX Runtime](https://github.com/microsoft/onnxruntime): MIT (`LICENSE-onnxruntime.txt`), DirectML: Microsoft 재배포 조건
- LLVM OpenMP(`libomp.dll`): Apache 2.0 with LLVM exceptions
- NVIDIA CUDA 런타임(`cudart`, `cublas`): [NVIDIA CUDA EULA](https://docs.nvidia.com/cuda/eula/)의 재배포 가능 파일
- [.NET](https://github.com/dotnet/runtime), [Anthropic C# SDK](https://github.com/anthropics/anthropic-sdk-csharp): MIT
- 이름 목록: EDRDG의 [JMnedict](https://www.edrdg.org/enamdict/enamdict_doc.html), CC BY-SA 4.0
