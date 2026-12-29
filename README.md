# TagMySpool

Read Bambu Lab filament RFID tags, and write your own, with a cheap ESP32 and RC522 reader and a simple desktop app for macOS or Windows.

<p align="center"><img src="images/photo-closed.jpg" width="560" alt="The finished reader in its 3D-printed case, white with a green circle on the lid"></p>

## What is it for?

Bambu Lab spools carry a small RFID tag. When you load one, the AMS reads the tag and sets the filament type and color for you. Spools from other brands have no such tag, so you have to set them by hand every time.

TagMySpool copies the data of a genuine Bambu Lab tag onto a blank tag. Stick it on any spool, and the AMS recognizes the spool as the Bambu Lab filament you chose. In practice, you pick the Bambu Lab material and color **closest to the filament you really have**.

With TagMySpool you can:

- **Read** a tag: material, color, weight, length, nozzle and drying temperatures, production date
- **Write** a blank tag, choosing from about 280 material and color combinations
- **Rewrite** a CUID tag you wrote before, when the spool is finished
- **Match a color**: pick any color and get the closest one available for that material

The app is available in English, Italian, Spanish, French, German, Brazilian Portuguese, Russian, Simplified Chinese, Japanese and Korean. It follows your system language.

## Project status

This is a young hobby project. Here is what has been tested so far:

| Feature | Status |
| --- | --- |
| Reading genuine Bambu Lab tags | Tested on real spools |
| Writing blank tags | Tested on real tags with both apps |
| Rewriting CUID tags | Tested on a real tag, erased and rewritten dozens of times |
| Recognition of written tags by the AMS | Works on a P1S with AMS. Other printers and AMS models have not been tested |
| macOS app | Runs on Apple silicon |
| Windows app | Reading and writing work on Windows 11 in a Parallels virtual machine. **Not yet tested on a physical PC** |

## What you need

- **ESP32-S3 Zero** board (the small one with a USB-C port)
- **RC522** RFID reader module (13.56 MHz)
- 7 jumper wires, or a soldering iron and some thin wire
- A USB-C cable that carries **data**, not only power
- **Blank tags**, to write your own (see below)

### Which tags to buy

Look for **MIFARE Classic 1K** tags with a **4-byte UID** and a **rewritable block 0**. Sellers usually call them:

- **CUID** (also "Gen2"): recommended, because it can be **rewritten**
- **FUID**: also fine, but can be written **only once**

Ordinary MIFARE Classic tags **will not work**, because their ID is fixed at the factory. NTAG tags (NTAG213, NTAG215 and so on) will not work either. Thin 25 mm round stickers are a convenient size for spools.

Plan for **two tags per spool**, one on each side: each AMS slot reads only one side.

## Wiring

> [!WARNING]
> Power the RC522 from **3.3 V**, never from 5 V. 5 V can damage it.

| RC522 pin | ESP32-S3 Zero pin |
| --- | --- |
| 3.3V | 3V3 |
| GND | GND |
| SDA (SS) | GPIO 10 |
| MOSI | GPIO 11 |
| SCK | GPIO 12 |
| MISO | GPIO 13 |
| RST | GPIO 9 |
| IRQ | not connected |

![Wiring diagram: seven colored wires between the RC522 and the ESP32-S3 Zero](images/wiring.png)

The order of the pins on your boards may differ: follow the printed labels, not the drawing. Keep the wires short.

## 3D-printed case

The `case/` folder has an optional case, about 67 × 49 × 31 mm. The RC522 sits under the lid and the ESP32 at the bottom, with an opening for the USB-C plug. The lid snaps on with four flexible tabs, without screws, and the circle on top shows where to place the tag.

- **`case.3mf`** has everything ready on one plate: the base, and the lid with its two-color design, plus print settings for a P1S. It is also among the files of the [latest release](https://github.com/masgar/TagMySpool/releases/latest).
- The **`.stl`** files are the separate parts: base, lid (`case_coperchio.stl`) and lid design (`case_logo.stl`).

Measure your boards before printing, because RC522 modules vary slightly. There are 19 mm under the RC522 for the ESP32 and the jumper wires. The ESP32 rests on a raised strip in the middle, with 4 mm of free space underneath, so the solder joints along its edges touch nothing. Two springs hold its back end and adapt to small differences in board size.

### Putting it together

![Animation of the assembly, from the wires to the lid](images/assembly.gif)

1. **Connect the seven wires** first. If you solder them, do it outside the case, because the iron would melt the plastic.
2. **Snap in the ESP32-S3 Zero**: USB-C into the opening first, then press the other end down until the two springs click over its edge. To remove it, push the springs back.
3. **Lay the RC522 on the four posts**, components facing up and wires tucked underneath.
4. **Press the lid on** until its four tabs click, with the circle over the antenna. To open it, pry at the notch on the side opposite the USB-C.

| Closed, with a tag on top | Open, with the RC522 in place |
| --- | --- |
| ![3D render of the closed reader with a round tag on the circle](images/reader.png) | ![Photo of the open case: the RC522 rests on its posts, with the four openings for the lid tabs](images/photo-inside.jpg) |

| Parts | Inside |
| --- | --- |
| ![Exploded view with the name of each part](images/exploded.png) | ![The two boards connected by seven wires, with the base see-through](images/inside.png) |

The two photos show the finished reader. The other pictures and the animation are 3D renders with simplified boards, so yours may look a little different.

## Installation

Download the files from the [latest release](https://github.com/masgar/TagMySpool/releases/latest). To build them yourself, see [Building from source](#building-from-source).

### 1. Install the firmware on the ESP32

You only need to do this once, and again when a new release has a new firmware. Use **Chrome** or **Edge**, on a Mac or a PC:

1. Connect the ESP32-S3 Zero to the computer.
2. Open Espressif's [web flasher](https://espressif.github.io/esptool-js/), click **Connect** and choose **USB JTAG/serial debug unit**.
3. Set the flash address to `0x0`, choose the `TagMySpool-…-firmware.bin` file and click **Program**.
4. When it finishes, unplug the board and plug it back in.

If the board does not connect, unplug it, hold its **BOOT** button while plugging it back in, and try again.

### 2. Install the app

**macOS** (macOS 14 or later, Apple silicon): unzip the macOS file and move **TagMySpool** to Applications. The app is not registered with Apple, so the Mac blocks it the first time. Open it once, then go to **System Settings > Privacy & Security**, scroll down and click **Open Anyway**.

**Windows** (Windows 10 or 11, 64-bit): unzip the Windows file and open **TagMySpool.exe**. There is nothing else to install. The app is not signed, so Windows may show a warning the first time: choose **More info**, then **Run anyway**.

## Building from source

### 1. Get the code and the tag data

The tag data comes from a separate community project, the [Bambu Lab RFID Library](https://github.com/queengooborg/Bambu-Lab-RFID-Library). Download this repository, open a terminal in its folder, then download the library into a folder named `library`:

```sh
git clone https://github.com/queengooborg/Bambu-Lab-RFID-Library.git library
```

### 2. Install the firmware on the ESP32

You need [PlatformIO](https://platformio.org/install/cli). Connect the ESP32-S3 Zero, then run:

```sh
pio run -t upload
```

PlatformIO finds the board by itself. If you have several boards connected, list them with `pio device list` and choose one, for example `pio run -t upload --upload-port COM3`.

If the upload does not start, unplug the board, hold its **BOOT** button while plugging it back in, and try again.

### 3. Build the app

Both apps are built **on a Mac**, with Python 3 and Apple's developer tools (`xcode-select --install`).

**macOS app** (macOS 14 or later, Apple silicon):

```sh
python3 mac/build.py
```

This creates `TagMySpool.app` in the main folder.

**Windows app** (Windows 10 or 11, 64-bit), which also needs the [.NET 11 SDK](https://dotnet.microsoft.com/download):

```sh
python3 windows/build.py
```

This creates `TagMySpool.exe` in the main folder, a single file to copy to the PC.

## How to use it

Connect the reader to the computer with the USB cable, then open TagMySpool.

### Read a tag

1. Click **Read**.
2. Hold the tag against the RC522 antenna, the flat area with the printed loops.
3. The spool on the left shows the color, with the tag details below it.

### Write a tag

1. Choose the **material** from the menu.
2. Click a **color**, or use **Exact color** to find the closest one available.
3. Click **Write** and confirm.
4. Place a **blank** tag on the antenna and **keep it still** until the app says it was written and verified.

If writing or erasing is interrupted, start it again with the **same color and the same tag**: the app picks up where it stopped.

### Rewrite a tag

Choose the new material and color and click **Write** as usual. If the tag was already written with TagMySpool, the app tells you what it contains and asks whether to replace it.

This works with **CUID** tags only. The app recognizes every tag in the Bambu Lab RFID Library, not only the ones it writes, and refuses the others. Genuine Bambu Lab tags cannot be rewritten: if one is recognized, the reader finds out and leaves it as it was.

### Put the tags on the spool

Each AMS slot reads one side of the spool: slots 1 and 3 the **right** side, slots 2 and 4 the **left**. Write two tags with the same material and color and stick one on each side, so the spool works in any slot. With a single tag, the spool must always go in a slot that reads that side.

Place them where a genuine Bambu Lab spool has its own, about 16 mm from the center hole. Before sticking them on for good, hold them with a piece of tape and try the spool in the AMS.

### Choose the serial port

The app finds the reader by itself. If you have several similar devices connected, choose the port in **Settings**: press `⌘,` on a Mac, or click the gear icon on Windows.

## Troubleshooting

| Problem | What to try |
| --- | --- |
| **ESP32 not found** | Use a USB cable that carries data, connect directly without a hub, and check the port in Settings |
| **Can't open the port** | Close any other program using it, such as a serial monitor |
| **The ESP32 is not responding** | Unplug and reconnect it. If that does not help, install the firmware again |
| **No tag detected** | Check the wiring, then move the tag slowly over the antenna |
| **Signal too weak** | Shift the tag slightly, keep it flat, and move metal objects away |
| **The tag is not empty** or **contains unknown data** | It was not written with TagMySpool, so the app leaves it alone: use another tag |
| **The tag is not rewritable** | Only CUID tags can be rewritten: use a new one |
| **Block 0 is not writable** | The tag has a fixed ID: you need a CUID or FUID tag |

## Good to know

- The printer will treat the spool as **genuine Bambu Lab filament** and use its settings. Check that the temperatures suit your filament before printing.
- A written tag holds the original spool's data, including its weight. Any estimate of the remaining filament may be wrong for your spool.
- All tags written with the same material and color are identical copies, including their ID. That is fine for the two sides of one spool. Two spools with the same tags in the AMS at the same time have not been tested.
- After updating the app, install the firmware from the same version too: rewriting needs both.

## Project structure

| Folder | Content |
| --- | --- |
| `firmware/` | Firmware for the ESP32-S3 |
| `case/` | 3D-printable case for the reader |
| `images/` | Pictures used in this page |
| `mac/` | macOS app (SwiftUI) and the translations shared by both apps |
| `windows/` | Windows app (C# and Avalonia) |

Code comments are in Italian.

`mac/known_tags.tsv` lists the tags the apps can replace. The build updates it from the library and never removes entries, so tags written with an older version are still recognized. Commit it when it changes.

To add a language, copy one of the folders in `mac/Localizations`, translate the text on the right of each `=`, and build the apps again. Corrections from native speakers are welcome.

## Credits

- [Bambu Lab RFID Library](https://github.com/queengooborg/Bambu-Lab-RFID-Library): the tag data, also used for `mac/known_tags.tsv`, released under the GPL-3.0 license
- [Bambu Research Group RFID Tag Guide](https://github.com/Bambu-Research-Group/RFID-Tag-Guide): research on the tag format
- [AMS Tag Writer](https://github.com/VolksRat71/bambu-ams-tag-ui): a similar Mac app for the Proxmark3, which showed that written tags can be reused and where to place them
- [MFRC522](https://github.com/miguelbalboa/rfid): the Arduino library for the RC522 reader
- [Avalonia](https://avaloniaui.net): the interface framework of the Windows app

## License

TagMySpool is released under the [GNU General Public License v3.0](LICENSE).

## Disclaimer

This is an unofficial project, not affiliated with or endorsed by Bambu Lab. Bambu Lab and AMS are names belonging to their respective owner. Use it at your own risk, on your own spools, and never to pass off other filament as a genuine Bambu Lab product.
