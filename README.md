# Alfaaz

**Copy the text shown in any video, or the words spoken in it.** Works with YouTube or any video on your computer. Hindi, English and Hinglish. Free, offline, no account.

## About

Alfaaz is free software that gets text out of videos. No more pausing and typing by hand: press a shortcut, the text is copied, and you paste it anywhere.

- **On-screen text:** draw a box on a playing video to copy the text inside it.
- **Spoken words:** Alfaaz listens to the video and writes down what is said.
- **Video files:** choose a video on your computer and get its spoken words without playing it.
- **Hindi your way:** spoken Hindi in Roman letters or देवनागरी.

Made for video editors, content creators, students, and anyone who needs captions, scripts or notes from a video.

## Download

| Computer | Download | Size |
|---|---|---|
| **Windows 10 / 11** (64-bit) | [**Alfaaz-Windows.zip**](https://github.com/editorlekhraj-cmd/alfaaz/releases/download/windows/Alfaaz-Windows.zip) | 1.7 GB |
| Windows, on-screen text only | [Alfaaz-Windows-small.zip](https://github.com/editorlekhraj-cmd/alfaaz/releases/download/windows/Alfaaz-Windows-small.zip) | 98 MB |
| **Mac** (M1 or newer, macOS 13+) | [**Alfaaz-Mac.zip**](https://github.com/editorlekhraj-cmd/alfaaz/releases/download/mac/Alfaaz-Mac.zip) | 1.6 GB |

The download is large because the speech model is included. That is why it works without internet.

![The Alfaaz window](docs/app.png)

## First launch

**Windows:** Right-click the ZIP and choose **Extract All**. Then open `Alfaaz.exe`. If Windows blocks it, click **More info**, then **Run anyway**.

**Mac:** Open the ZIP, move Alfaaz to **Applications** and open it. If macOS blocks it, go to **System Settings > Privacy & Security** and click **Open Anyway**. Then turn on **Screen Recording** and reopen the app.

You see this warning because the app has no paid developer certificate. All the code is here for you to check.

## How to use

| To copy | Windows | Mac |
|---|---|---|
| Text shown in a video | `Ctrl + Alt + X`, then draw a box | `Control + Option + X`, then draw a box |
| Words spoken in a video | `Ctrl + Alt + S` to start, same keys again to copy | `Control + Option + S` to start, same keys again to copy |
| Words from a video file | Click **Choose video file** | Click **Choose video file** |

[See the picture guide](docs/guide-en.png) ([Hinglish](docs/guide.png))

## Questions

**Getting the wrong words?** Play only one video while copying speech. Music or sound from another tab gets mixed in.

**No text found?** Pause the video on a clear frame and draw a slightly bigger box.

**Is my video uploaded anywhere?** No. Everything happens on your computer.

**Problem or idea?** [Tell us here](https://github.com/editorlekhraj-cmd/alfaaz/issues/new).

## Credits

Alfaaz is built on these projects, each under its own license: [Whisper](https://github.com/openai/whisper) and [whisper.cpp](https://github.com/ggml-org/whisper.cpp) (MIT), [PaddleOCR PP-OCRv5](https://github.com/PaddlePaddle/PaddleOCR) (Apache 2.0), [FFmpeg](https://ffmpeg.org) (GPL; Windows build: [gyan.dev](https://www.gyan.dev/ffmpeg/builds/)), [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT), [OpenCV](https://opencv.org) (Apache 2.0), [NumPy](https://numpy.org) (BSD), [Python](https://python.org) (PSF), and a Hindi word list (GPL, [details](models/hindi-words)).
