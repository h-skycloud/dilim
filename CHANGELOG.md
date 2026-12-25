# Changelog

What changed in each version of Dilim, for the people using it. The release workflow puts the section of the version it
publishes in the GitHub release notes.

Start a section with an `<!-- update -->` block (hidden on GitHub). The app's update notice shows its level and its
one-line summaries in the user's language (a line per change; a language without lines shows the English ones):

- `required`: wrong or lost results, security, Dilim not starting. The card shows every time Dilim starts.
- `recommended`: bug fixes. The card shows once per version.
- `optional`: new features only. No card, the sidebar button only.

## 1.5.0

<!-- update
level: optional
tr: Yeni araç, Ruhsat paftaları: PDF'yi paftalara ayırır, her birini PDF/A yapar ve dijital ruhsat projesi yönetmeliğine göre adlandırır. Önizlemede büyük PDF çizimleri çok daha akıcı
en: New tool, Building permit sheets (Türkiye): splits a PDF into sheets, turns each into PDF/A and names it as the regulation asks. Large PDF drawings are much smoother in the preview
-->

- **Building permit sheets (Türkiye).** Digital permit projects have to be handed in as PDF/A, one file per sheet, under
  names of nine codes (regulation of 5 August 2026, Resmî Gazete 33331, in force from 1 September 2027). The new tool
  makes such files from the PDFs CAD programs export. It reads what a sheet is from its bookmark, its file name or the
  title in the drawing; what it can't tell is chosen from the regulation's lists, for several sheets at once if you like.
  Drawings stay vector drawings: a sheet that can't become PDF/A without changing it is left out, and the list says why.
  The tool shows up when Dilim speaks Turkish or Windows is set to Türkiye.
- **Full drawings.** Zooming and moving in a large PDF drawing in the preview is up to ten times faster: the page stays
  loaded instead of being read again for every picture.

## 1.4.8

<!-- update
level: required
tr: Kendi kendine başvuran özel hazırlanmış bir YAML dosyası artık Dilim'i kapatamaz
en: A specially made YAML file that refers to itself can no longer close Dilim
-->

- **A YAML file can no longer close Dilim.** A specially made file that refers to itself ended the program while it was
  read. Such a file is now refused with a message (YamlDotNet 18.1.2, GHSA-r5w3-c3gf-w53h).

## 1.4.7

<!-- update
level: recommended
tr: Dilim'in arada bir kendiliğinden kapanmasına yol açan hata giderildi
tr: Fare ve klavye dinleyicisi, ör. dokunmatik yüzeyde iki parmakla kaydırırken artık boşuna yeniden kurulmaz
en: Fixed a crash that could close Dilim by itself now and then
en: The mouse and keyboard hook is no longer reinstalled for nothing, e.g. while scrolling with two fingers on a touchpad
-->

- **No more crash when the input hook stops.** A key press or mouse move that arrived in the moment the global input hook
  was being stopped ended Dilim: when it reinstalled the hook, and sometimes on quitting. The native hook is now stopped
  first, and its event queue is closed only after that.
- **Fewer needless reinstalls.** Dilim took any input Windows reported without a hook event as a sign that Windows had
  dropped the hook. Windows also counts input that such hooks never see, like two-finger scrolling on a precision
  touchpad. Dilim now reinstalls the hook only when the cursor moves, or keys are pressed, without the hook noticing.

## 1.4.6

<!-- update
level: recommended
tr: Dilim'in yeni adresi github.com/hgbulut/dilim: güncellemeler, indirmeler ve sorun bildirme artık doğrudan oradan
en: Dilim's new address is github.com/hgbulut/dilim: updates, downloads and issue reports now go there directly
-->

- **New address.** Dilim's repository moved to https://github.com/hgbulut/dilim. The update check, the links in the app
  and its messages use it directly; until this version they reached it through GitHub's redirect from the old address.
  Nothing else changes: settings, presets and engines stay as they are.

## 1.4.5

<!-- update
level: recommended
tr: RustyFiles masaüstü örtüsünde de Boşlukla önizleme ve kısayollar çalışır (mevcut pano korunur)
tr: Boşlukla önizleme artık kesintiye uğramaz: RustyFiles’ta Esc sonrası imleçteki dosya önizlenir, takılı kalan değiştirici/Boşluk tuşları ve Windows’un düşürdüğü klavye kancası otomatik kurtarılır
tr: Kısayollar › Hızlı önizleme kartı RustyFiles DirectLook, kapalı betik izni ya da başka bir Boşluk önizleyici devredeyken uyarır ve yanlış DirectLook çakışma uyarısı giderildi
en: Space preview and shortcuts now work on RustyFiles’ desktop cover too, preserving your clipboard
en: Space preview no longer stops working after closing with Escape or UAC/lock transitions: falls back to RustyFiles’ focused cursor item, reads live Windows modifier state, recovers from missed Space key-up events, and reinstalls the keyboard hook if Windows drops it
en: Shortcuts › Quick preview warns when RustyFiles DirectLook, a disabled RustyFiles script-pipe setting, or another Space previewer takes Space, without false warnings when DirectLook is off
-->

- **RustyFiles desktop cover support.** When RustyFiles covers the Windows desktop (`shell_desktop_cover`), Dilim now
  detects the desktop cover window, reads the selected desktop file(s) for both Space preview (including arrow-key
  navigation) and selection shortcuts while preserving the existing clipboard, and resolves the desktop folder for
  clipboard-image saves.
- **Reliable Space preview across RustyFiles, Escape, and Windows hook hiccups.**
  - When closing a preview with `Escape` in RustyFiles clears `selection` while leaving `cursor` on the focused file,
    Dilim’s Space preview now falls back to RustyFiles’ `cursor` item instead of doing nothing.
  - On Windows, global shortcut and Space-preview checks now read live modifier state via `GetAsyncKeyState` so stale
    `libuiohook` modifier bits (after UAC, lock screen, `Alt+Tab`, or RustyFiles’ Win-key hook) never silence Space.
  - `PreviewKeyDetector` recovers automatically if a `Space` key-up event is missed and ignores `Ctrl` commands such as
    `Ctrl+C`; closing an active preview window with `Space` no longer races with the global hook to reopen it; minimized
    preview windows no longer block reopening.
  - A lightweight Windows hook health watchdog detects when Windows silently evicts the low-level keyboard hook (while
    respecting elevated/UIPI windows) and automatically reinstalls it.
- **Quick preview conflict status on Shortcuts.** Under **Shortcuts › Quick preview**, Dilim now tells you directly when
  RustyFiles DirectLook is handling Space, when RustyFiles' *Settings › Advanced › “Let scripts read the open folders”*
  (`state_api`) setting is off, or when another Space previewer (QuickLook, PowerToys Peek) is running. The status
  refreshes automatically when Dilim returns to focus.
- **No false DirectLook warning when disabled.** `OtherSpacePreviewName()` now checks RustyFiles' `directlook_enabled`
  setting before reporting a lingering `directlook` process as a competing Space previewer, and `DILIM_TRACE_GESTURES=1`
  now logs explicitly when Space is left to RustyFiles DirectLook.

## 1.4.1

<!-- update
level: recommended
tr: Boşlukla önizleme Windows 11 sekmelerinde ve masaüstünde daha güvenilir açılır; gizli imleçler önizlemeyi engellemez
tr: .doc, .dwg, .dxf ve .stl önizlemeleri güçlendirildi: başka biçimde kaydedilmiş .doc dosyaları algılanır, Türkçe kod sayfaları ve açık çizim/model dosyaları okunur
tr: Çakışan önizleme uygulamaları (QuickLook, RustyFiles DirectLook, PowerToys Peek) bildirilir ve tam ekrandan çıkınca pencere çerçevesi düzelir
en: Space preview opens more reliably in Windows 11 Explorer tabs and on the desktop, without hidden carets blocking it
en: .doc, .dwg, .dxf and .stl preview hardened: detects .doc files saved in other formats, uses the document's ANSI code page, and opens drawings/models held by another program
en: Reports competing Space previewers (QuickLook, RustyFiles DirectLook, PowerToys Peek) and restores the preview card frame after full screen
-->

- **Space preview on Windows 11 and desktop.** Space now works reliably in Windows 11 multi-thread Explorer tabs and on
  the desktop (reading desktop selection via ShellWindows, falling back to `GetGUIThreadInfo(0)` for focus, and ignoring
  stale hidden/background carets that previously blocked Space). Recognized Explorer file list classes now also include
  `DUIViewWndClassName`, `ShellTabWindowClass` and `UIItemsView`.
- **Other Space previewers and RustyFiles.** Detects QuickLook, RustyFiles DirectLook and PowerToys Peek when they are
  running, and shows the RustyFiles permission notice if Space is pressed while RustyFiles' pipe setting is off.
  Setting `DILIM_TRACE_GESTURES=1` logs why Space was ignored or returned an empty selection.
- **Office `.doc` and CAD/3D `.dwg`, `.dxf`, `.stl` preview.** `.doc` files actually saved as `.docx`, RTF, HTML or
  MHTML are detected by content; binary Word `.doc` files honor the document's ANSI language code page (including
  Turkish Windows-1254) and fall back to LibreOffice/Pandoc conversion when the built-in reader hits an unsupported
  variant. `.dwg`, `.dxf` and `.stl` open with shared read/write/delete access so files currently open in CAD or
  slicers still preview; `.dwg`/`.dxf` drawings with content on extra paper-space layouts fall back to those blocks,
  and 3D previews immediately fall back to the software render when OpenGL initialization or framebuffer resize fails.
- **Preview window & stability fixes.** Closing or leaving full screen restores the preview card frame; media controls
  no longer allocate a new hidden cursor on every tick; OpenGL texture decoding/upload is synchronized; RustyFiles
  folder and selection lookups run off the UI thread; `WaveOutput` no longer leaks an unused `AutoResetEvent`; and
  Windows CI now runs `Dilim.Platform.Tests` along with preview, compare, shortcut clash and PDF organizer tests.

## 1.4.0

<!-- update
level: optional
tr: Önizleme: Dosya Gezgini'nde bir dosya seçip Boşluk tuşuna basınca dosya açılmadan gösterilir; PDF, Office, DWG/DXF, 3B modeller (IFC, SKP, FBX, OBJ, STL, DAE, GLB), görsel, video, ses, yazı tipi, arşiv ve kod dosyaları. Ok tuşlarıyla sonraki dosyaya geçer
tr: Dosya işlemleri çarkında Önizle dilimi; Boşluk tuşu Kısayollar sayfasından kapatılabilir
en: Preview: select a file in File Explorer and press Space to see it without opening it; PDF, Office, DWG/DXF, 3D models (IFC, SKP, FBX, OBJ, STL, DAE, GLB), pictures, video, sound, fonts, archives and code. The arrow keys go on to the next file
en: A Preview slice in the file actions pie; the Space key can be turned off on the Shortcuts page
-->

- **Preview.** Select a file in File Explorer or on the desktop and press Space. Space again or Esc closes the window;
  hold Space to look only as long as it is held. The window leaves the focus in Explorer, so the arrow keys go on to the
  next file. The Preview slice in the file actions pie does the same, also in other file managers. Dilim shows PDF, Word,
  PowerPoint, Excel, EPUB and text documents, DWG and DXF in 2D and 3D, IFC, SketchUp, FBX, OBJ, STL, DAE, PLY, 3MF and
  GLB models, SVG, pictures with PSD and camera RAW, video and sound, fonts, the contents of archives, and code with its
  colours. Video and sound need FFmpeg; PPT, ODP, CDR and VSD need LibreOffice or another engine. Of a Rhino .3dm file
  only its details are shown, and ACIS solids in drawings are left out. The Space key and sound work on Windows only.
- **Space and other programs.** RustyFiles keeps its own preview on Space while that is on. With QuickLook running, both
  previews open; Dilim says so once. Turn Dilim's Space key off under Shortcuts › Quick preview.
- **From the command line.** `Dilim.exe --preview <file>` opens the preview, for other file managers and scripts.
- **Fixed:** the waveform in the sound tools had a white background in the dark theme.

## 1.3.1

<!-- update
level: recommended
tr: RustyFiles'ta çalışır: klasör pencerelerinde, dock'unda ve masaüstünde kısayol çarkı açar; seçili dosyaları RustyFiles'ın "Betikler açık klasörleri okuyabilsin" ayarıyla okur, ayar kapalıysa hangi ayarın açılacağını söyler
tr: Görev çubuğu kendini gizlerken Dilim'in kartları ve bildirimleri artık onun altında kalmaz
en: Works in RustyFiles: the shortcut opens the pie in its folder windows, its dock and on its desktop; the selected files are read through RustyFiles' "Let scripts read the open folders" setting, and while it is off Dilim says which setting to turn on
en: With a taskbar that hides itself, Dilim's cards and notices no longer go under it
-->

- **RustyFiles.** Dilim takes RustyFiles' windows (its folders, its dock, the desktop it covers, its preview) for a
  file manager, so the shortcuts and mouse gestures work in them as in Explorer. The selection shortcut asks RustyFiles
  what is selected and which folder is open; for that, turn on Settings › Advanced › "Let scripts read the open
  folders" in RustyFiles. While it is off, a card says so. A clipboard picture is saved in the folder open in
  RustyFiles. RustyFiles takes Ctrl + Alt for AltGr, so Ctrl + Alt + Space is Space to it and also opens its preview:
  to open only the pie there, choose another shortcut, or a key no keyboard has.
- **Cards above a self-hiding taskbar.** With the taskbar set to hide itself (RustyFiles' dock sets it so), Windows
  leaves it in the screen's working area, and Dilim's cards and notices in the bottom-right corner went under it when it
  showed. They now stay above it.

## 1.3.0

<!-- update
level: optional
tr: Karşılaştır: en fazla dört görseli yan yana, alt alta, ızgarada ya da üst üste açar; yakınlaştırınca ve kaydırınca hepsi birlikte hareket eder, üst üste görünümde katmanların sırası ve opaklığı ayarlanır, farklar gösterilir
tr: Klavyede olmayan bir tuş (F13–F24, Scroll Lock, Pause) tek başına kısayol olabilir: farenin ya da makro klavyenin bir düğmesine atanınca çarkı tek tuşla açar
tr: Dilim daha hızlı açılır ve kurulum klasörü küçülür
en: Compare: opens up to four pictures side by side, stacked, in a grid or as layers; zooming and panning move them all together, and as layers their order and opacity can be set and the differences shown
en: A key no keyboard has (F13–F24, Scroll Lock, Pause) can be a shortcut on its own: given to a mouse or macro keyboard button, it opens the pie with one press
en: Dilim starts faster and its folder is smaller
-->

- **Compare.** Select two to four pictures and choose Compare in the Tools pie. Side by side, Stacked, Grid (three or
  four pictures) or Layers. The wheel zooms around the pointer, dragging pans, a double click fits the picture or shows
  it at 100 %; with Move together on, every picture follows. As Layers, the list on the right (top first) shows or
  hides each picture, moves it up or down and sets its opacity; Show difference turns what matches black, so only
  the changes stand out. Save view saves what is shown as a PNG next to the first picture. RAW, HEIC, PSD and the
  other formats the picture tools read open too; of more than four, the first four.
  Large photos open smaller to keep memory low: all pictures together keep at most 48 megapixels (two pictures up to 24
  each, a camera photo in full detail), opened two at a time, about 190 MB for four. The badge and 100 % use the size
  in the file. The difference is worked out as the pictures are drawn, at no extra cost.
- **A key no keyboard has.** Shortcuts › a gesture's key: Key no keyboard has offers F13–F24, Scroll Lock and Pause, on
  their own, without Ctrl or Alt. Set a mouse button or a macro keyboard key to send it in that device's own app (the
  mouse maker's software, for one), and that button alone opens the pie: with files selected in Explorer, say, without
  dragging them.
- **Faster start, smaller folder.** Dilim comes precompiled: it starts about a third sooner, and nearly twice as fast
  right after Windows starts. About 100 MB of debug files no longer come with it; updating removes them.

## 1.2.0

<!-- update
level: optional
tr: Kısayol çakışması uyarısı: Dilim'in bir kısayolunu başka bir program da kullanıyorsa Kısayollar sayfası söyler ve boş bir kısayol önerir
tr: Hiçbir dosya seçili değilken kısayola basınca panodaki resim (ekran görüntüsü, kopyalanan görsel) çarkta açılır; dönüştürülen dosya açık klasöre kaydedilir
en: Shortcut clash warning: when another program uses one of Dilim's shortcuts, the Shortcuts page says so and offers a free one
en: With nothing selected, the selection shortcut opens the clipboard's picture (a screenshot, a copied image) in the pie; the result is saved in the open folder
-->

- **Shortcut clashes.** Another program (Orbit, for one) may register Ctrl + Alt + Space or Ctrl + Alt + T too; pressing
  it then runs both. The Shortcuts page marks such a shortcut and offers a free one with the same key in one click, and
  a minute after Dilim starts a card in the corner says so once per shortcut. Dilim sees shortcuts registered with
  Windows; programs that only listen to the keyboard, as Dilim does, can't be seen.
- **The clipboard's picture.** With nothing selected, the Convert or Tools shortcut opens the picture on the clipboard
  (a Win + Shift + S screenshot, a picture copied in a browser) in the pie, named like "Clipboard 2026-12-16 15.30.12".
  A conversion saves only its result, in the folder open in Explorer (or on the desktop; elsewhere, in the browser
  files folder of Settings › General); a tool saves the picture there first. Esc leaves nothing behind. Windows only.

## 1.1.2

<!-- update
level: optional
tr: PDF sayfalarını düzenle: boş sayfa ekleme (Insert tuşu da ekler)
tr: PDF ya da görselleri pencereye sürükleyip bırakarak araya sayfa ekleme; “Dosyadan sayfa ekle” düğmesi
en: Organize PDF: add blank pages (the Insert key adds one too)
en: Drag PDFs or pictures onto the window to add pages where you drop them; “Add pages from a file” button
-->

- **Organize PDF** adds pages: "Add blank page" puts an empty page after the selected one (the size of the page before
  it), "Add pages from a file" adds the pages of other PDFs and pictures, and the "+" tile at the end does both.
- Drag PDFs or pictures (JPG, PNG, WEBP, HEIC and others) onto the window: their pages go in where you drop them. A
  picture becomes a page of its own at its proportions, upright as it was taken; it can be turned, duplicated and moved
  like any page.

## 1.1.1

<!-- update
level: recommended
tr: “Sıkıştır” artık ZIP yapar ve her pie'ın ana dilimlerinde; PDF'te ilk dilim
tr: Dosya küçültme “Boyut düşür” adıyla Araçlar pie'ında; PDF için “PDF boyutunu düşür” arka yüzde
tr: Araç çubuğu sayfasında pie içe/dışa aktarma düğmeleri kendi satırında
en: “Compress” makes a ZIP and sits on the front of every pie; first on the PDF pie
en: Making files smaller is “Reduce size” on the tools pie; “Reduce PDF size” is on the PDF pie's back face
en: Pie import/export buttons on their own row on the Toolbar page
-->

- **Compress means ZIP.** "Compress" packs the selection into one ZIP. It is on the front of every built-in pie with
  room for it, and the first slice of the PDF pie.
- **Reduce size** is the tool that makes files smaller (pictures, video, sound and PDF, with its levels and live
  preview). It is the first slice of the tools pie; on the PDF pie, "Reduce PDF size" is the first slice of the back
  face (Tab).
- On the Toolbar page, "Import pie" and "Export pie" have a row of their own inside the profile card.

## 1.1.0

<!-- update
level: recommended
tr: Tüm pencereler yeni kart tasarımında: düzenleyiciler, adlandırma, motor kurulumu, raf ve bildirimler
tr: Pie'da hızlı seçim: 1–9 tuşları, yön ile seçim, turbo mod, sağ tık ile geri, ekran ortasında açma
tr: Raf: küçük önizlemeler, proje başına raflar, Shift ile sürükleyip pie dilimine bırakma, sonuçları rafa ekleme
tr: Uygulamaya özel pie, pie dışa/içe aktarma ve kendi dilimlerin (web adresi, komut, programla aç)
en: Every window in the new card design: editors, renaming, engine setup, shelf and notices
en: Quicker pie: keys 1–9, choosing by direction, turbo mode, right-click to go back, opening in the middle
en: Shelf: thumbnails, a shelf per project, Shift+drag onto a pie slice, results added to the shelf
en: Pies for specific apps, pie export/import and slices of your own (web address, command, open with)
-->

- **One design everywhere.** The preset and group editors, file renaming, LibreOffice options, the close question,
  engine setup, messages and the shelf open in the same soft card as the tools, with a round close button and the
  buttons at the bottom. The corner notices share its corners, and the update card links to the full notes.
- **Choosing faster in the pie** (Settings → Shortcuts → Quick choice): keys 1–9 and 0 choose a slice; past the ring,
  the slice the pointer points at is chosen; opened with a shortcut, move to a slice while holding the keys and let go
  (turbo); right-click or the centre goes back from a group's ring; the pie can open in the middle of the screen.
- **Shelf:** pictures of images, PDFs and videos; shelves per project (click the title); Shift+drag a row to open the
  pie and drop it on a slice; optionally, what conversions and tools save goes on the shelf (Settings → General).
- **Pies for an app:** a donut can be limited to apps (Settings → Toolbar → Apps), and opens ahead of the general one
  over them. A single pie exports to a `.dilim-pie.json` file and imports back.
- **Your own slices** on the file actions pie: open a web address (`{name}` and the like are filled in), run a command
  or open the files with a program.
- Each release also carries winget manifests.

## 1.0.1

<!-- update
level: recommended
tr: PDF sıkıştırma artık PDF menüsünün ilk dilimi ve boyut düşürücüyü doğrudan açar
tr: Yolları kopyala, Taşı, Paylaş, Terminal ve diğer hızlı araçlar yeni pencere tasarımında
tr: Yolları kopyala: tam yol veya yalnız ad, satır ya da boşluk ayırıcı, tırnak ve önizleme
en: Compress PDF is now the first slice of the PDF menu and opens the size reducer directly
en: Copy paths, Move, Share, Terminal and the other quick tools use the new window design
en: Copy paths: full path or name only, line or space separator, quotes and a preview
-->

- **Compress PDF** is the first slice of the PDF menu and opens the PDF size reducer with its levels and live preview.
- The quick tools and file actions (Copy paths, Copy, Move, Share, Open Terminal, Add background, Remove audio, Split
  PDF, Create PDF, Extract archive) open in the same card as every other tool, with the selected files and pictures of
  them on top and only the settings each one has.
- **Copy paths** can copy full paths or names only, one per line or separated by spaces, optionally in quotes, with a
  preview of the text.
- **Move** shows the chosen folder before moving; **Add background** offers its colours as swatches.

## 1.0.0

<!-- update
level: recommended
tr: Her araç artık kendi penceresinde: önizleme, sürüklenebilir kutular, film şeridi ve dalga formu
tr: Video: hız, kare kaydetme, kırpma, kesme, bölme ve bölgesel gizleme
tr: Ses: kesme, kanallar, normalleştirme, görselleştirici ve bip
tr: Fotoğraf: kırpma, düzenleme, not ekleme, gizleme (yüz ve metin algılama), kolaj, meta veri
tr: Sıkıştırma: resim, video ve ses için Dengeli/Güçlü ve hedef dosya boyutu
en: Every tool has its own window: previews, draggable boxes, film strip and waveform
en: Video: speed, frames, crop, trim, split and redaction by time range
en: Audio: trim, channels, normalize, visualizer and bleep
en: Photos: crop, edit, annotate, redact (face and text detection), collage, metadata
en: Compress pictures, video and sound: Balanced/Strong and a target file size
-->

Every tool now opens in a window of its own, with what it works on in front of you.

- **Photos.** *Crop* with a box, preset ratios and exact pixels. *Edit photo* with a live preview: exposure,
  brightness, contrast, highlights, shadows, whites, blacks, gamma, temperature, tint, saturation, vibrance, hue,
  clarity, dehaze, grain and noise reduction. *Annotate* with arrows, pen, text, rectangles, ellipses, highlighter,
  numbered labels, a magnifier and inserted pictures. *Redact* several areas with a solid colour or pixelation;
  *Faces* and *Text* find them for you on this computer (Windows' own detection). *Collage* in a grid, row, column or
  featured layout with canvas, width, spacing, corners, background and order.
- **Video.** *Change speed* from 0.25× to 4× (sound keeps its pitch), *save frames* as full-size PNGs, *crop* with the
  original sound kept as it is, *trim* with handles or exact times, *split* at points or into equal parts, *redact*
  boxes that each have their own time range, *join* clips of different shapes.
- **Audio.** *Trim* on the waveform (silent ends removed if you like), *convert channels* with left and right volume
  and a preview of each, *normalize* to a target loudness with input and output levels, *visualize* as a moving
  waveform or a still picture in landscape, portrait or square, *bleep* several sections and compare.
- **Compress** pictures, video and sound: Balanced or Strong, a smaller size, and a target file size or share.
- **Metadata:** every field of a picture, recording, video or PDF, grouped and searchable; change, remove, or remove
  everything.
- **PDF:** reduce size, organize pages and merge, as in 0.4 and 0.5.

## 0.5.0

<!-- update
level: recommended
tr: PDF sayfalarını düzenle: sayfaları sürükleyerek sırala, döndür, çoğalt ya da kaldır
tr: Birden çok PDF seçince sayfaları tek dosyada birleşir; istersen hepsi aynı genişlikte
tr: Güncellemeden sonra yeni sürüm, arkada açık kalan eski Dilim'in yerini alır
en: Organize PDF pages: drag to reorder, rotate, duplicate or remove pages
en: Pages of several PDFs are combined into one file; optionally all the same width
en: After an update the new version replaces an older Dilim still running in the background
-->

- **Organize PDF pages:** every page as a card to drag into a new order, rotate, duplicate or remove; "Reset Order"
  brings the original back. Keyboard: ←/→ select, Alt+←/→ move, R rotate, Ctrl+D duplicate, Delete remove. With
  several PDFs selected, their pages are combined into one file. "Make all pages the same width" scales pages to the
  narrowest one.
- **Updates take effect at once:** when an older Dilim is still running (started with Windows, or installed in another
  folder), opening the new version asks it to quit and takes its place.

## 0.4.0

<!-- update
level: optional
tr: PDF boyutunu düşür: Akıllı ya da Düzleştir, beş seviye, ölçülen boyut ve kalite, hedef boyut
tr: Kaliteyi karşılaştır: aynı sayfanın önce ve sonra hali yan yana
tr: PDF birleştir ve Videoları birleştir yeni pencerelerinde; sırayı küçük görsellerle düzenle
en: Reduce PDF size: Smart or Flatten, five levels, measured size and quality, a target size
en: Compare quality: the same part of a page before and after, side by side
en: Merge PDFs and Join Videos in new windows; arrange the order with thumbnails
-->

- **Reduce PDF size:** pick Smart (only pictures are downsized; text and lines stay sharp and selectable) or Flatten
  (every page becomes one picture, for drawing-heavy sheets), then one of five levels: Light, Print, Balanced, Screen,
  Smallest. The size and quality shown are measured on your file, not estimated. Type a target size, or pick 5, 10, 20
  or 25 MB, and the best quality that stays under it is chosen, between levels too. "Compare quality" shows the same
  part of a page before and after.
- **Merge PDFs and Join Videos** open in a new window: the files with their first page or a frame, in the order you
  selected them, to rearrange before merging. Joined videos take their size and frame rate from the first clip; clips
  of other shapes are fitted inside it, and clips with and without sound can be joined together.

## 0.3.1

<!-- update
level: recommended
tr: Dilim Windows açılırken tepside başlar; kısayollar her an hazırdır
tr: Pencereyi kapatınca Dilim tepside çalışmaya devam eder (Genel ayarlarından değiştirilebilir)
tr: Tema sayfasındaki önizleme sadeleşti: örnek kontroller vurgu rengini gösterir, ayarlar anında kaydedilir
en: Dilim starts in the tray when Windows starts, so its shortcuts are always ready
en: Closing the window keeps Dilim running in the tray (change it under General)
en: The Theme preview is clearer: sample controls show the accent, settings save as you change them
-->

- **Ready in the background:** Dilim starts in the tray when you sign in to Windows and keeps running there when its
  window is closed, so the pie shortcuts and the drag gesture always work. Both can be changed under General; Setup
  ticks "Start with Windows" by default.
- **Theme preview:** the sample button, switch and progress bar under the pie show the accent colour and can no longer
  be mistaken for settings. Theme changes are saved as you make them.

## 0.3.0

<!-- update
level: recommended
tr: Raf: dosyaları rafa bırak, bir ya da birkaçını istediğin uygulamaya sürükle; raf yeniden başlatınca da hatırlar
tr: Raf tepsi menüsünden açılır; klasörde göster, yolu kopyala ve dönüştürmeye gönder
tr: Yeni kurulum ekranı ve "Yenilikler" slaytları
en: The shelf: drop files on it and drag one or several into any app; it remembers them after a restart
en: Open the shelf from the tray; show in folder, copy path and send to conversion
en: A new setup window and "What's new" slides
-->

- **Shelf (Raf):** drag one file or a selection out into Explorer, mail, chat or any app. Drop files and folders on
  the shelf or pick them with +. Ctrl/Shift multi-select, Delete, Ctrl+A, Ctrl+C (paths), Enter (open), Alt+↑/↓
  (reorder), right-click menu (open, show in folder, copy path, convert, remove). The shelf keeps references only and
  remembers them after a restart. Tray menu → Shelf.
- **Setup and slides:** the setup window draws Dilim's four-slice mark; "What's new" shows the shelf, the pie, the
  catalogue, themes and languages.

## 0.2.0

First Dilim release: product name and mark, radial tool and file-action pies, FileConverter preset import, catalogue,
standalone Windows Setup and portable packages. See docs/DILIM-0.2.0.md.
