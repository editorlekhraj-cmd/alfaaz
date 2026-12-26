# Alfaaz

**Video mein jo likha ya bola hai, use copy karo.** YouTube ya apne computer ki koi bhi video. Hindi, English, Hinglish. Free, bina internet, bina account.

*Copy the text shown in any video, or the words spoken in it. Hindi, English and Hinglish, offline, for Windows and Mac.*

## About

Alfaaz ek free software hai jo video se text nikaalta hai. Video rokkar haath se type karne ki zaroorat nahi: shortcut dabao, text copy ho jata hai, jahan chaho paste karo.

**Kya karta hai**
- **Screen ka text:** chalti video par box banao, usme likha text copy.
- **Bola hua:** video ki awaaz sunkar shabd likh deta hai.
- **Video file:** apne computer ki video do, uska bola hua text mil jata hai. Video chalani nahi padti.
- **Hindi apni pasand se:** boli hui Hindi Roman ya देवनागरी mein.

**Kiske kaam ka hai:** video editors, content creators, students, aur jise bhi video se caption, script ya notes chahiye.

**Kya khaas hai:** Hindi, English aur Hinglish teeno samajhta hai. Sab kuch tumhare computer par hota hai, video kahin upload nahi hoti. Internet ya account nahi chahiye.

## Download

| Computer | Download | Size |
|---|---|---|
| **Windows 10 / 11** (64-bit) | [**Alfaaz-Windows.zip**](https://github.com/editorlekhraj-cmd/alfaaz/releases/download/windows/Alfaaz-Windows.zip) | 1.7 GB |
| Windows, sirf screen ka text | [Alfaaz-Windows-small.zip](https://github.com/editorlekhraj-cmd/alfaaz/releases/download/windows/Alfaaz-Windows-small.zip) | 98 MB |
| **Mac** (M1 ya naya, macOS 13+) | [**Alfaaz-Mac.zip**](https://github.com/editorlekhraj-cmd/alfaaz/releases/download/mac/Alfaaz-Mac.zip) | 1.6 GB |

Badi file isliye hai kyunki awaaz samajhne wala model andar hi hai. Tabhi internet nahi chahiye.

![Alfaaz ki window](docs/app.png)

## Pehli baar kholna

**Windows:** ZIP par right-click, **Extract All**. Phir `Alfaaz.exe` kholo. Windows roke to **More info**, phir **Run anyway**.

**Mac:** ZIP kholo, Alfaaz ko **Applications** mein daalo aur kholo. Mac roke to **System Settings > Privacy & Security** mein **Open Anyway**. Phir **Screen Recording** on karke app dobara kholo.

Yeh warning isliye aati hai kyunki app par paid developer certificate nahi hai. Poora code yahin hai, khud dekh sakte ho.

## Istemal

| Kya copy karna hai | Windows | Mac |
|---|---|---|
| Video par likha text | `Ctrl + Alt + X`, phir box banao | `Control + Option + X`, phir box banao |
| Video mein bola hua | `Ctrl + Alt + S` se shuru, wahi dobara dabao to copy | `Control + Option + S` se shuru, wahi dobara dabao to copy |
| Computer ki video file | **Choose video file** dabao | **Choose video file** dabao |

[Photo wali guide dekho](docs/guide.png)

## Sawaal

**Shabd galat aa rahe hain?** Awaaz copy karte waqt sirf ek video chalao. Gaana ya doosra tab chal raha ho to awaazein mil jaati hain.

**Text nahi mila?** Video ko saaf frame par rokkar thoda bada box banao.

**Meri video kahin jaati hai?** Nahi. Sab kuch tumhare computer par hi hota hai.

**Dikkat ya idea?** [Yahan likho](https://github.com/editorlekhraj-cmd/alfaaz/issues/new).

## Credits

Alfaaz in projects par bana hai, har ek apne license ke saath: [Whisper](https://github.com/openai/whisper) aur [whisper.cpp](https://github.com/ggml-org/whisper.cpp) (MIT), [PaddleOCR PP-OCRv5](https://github.com/PaddlePaddle/PaddleOCR) (Apache 2.0), [FFmpeg](https://ffmpeg.org) (GPL; Windows build: [gyan.dev](https://www.gyan.dev/ffmpeg/builds/)), [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT), [OpenCV](https://opencv.org) (Apache 2.0), [NumPy](https://numpy.org) (BSD), [Python](https://python.org) (PSF), aur Hindi word list (GPL, [details](models/hindi-words)).
