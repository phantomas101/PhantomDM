# دليل استخدام PhantomDM — User Guide

> ملحوظة: هذا الدليل يصف البرنامج كما هو مخطط له في مراحله الكاملة.
> بعض المزايا (الواجهة، الإضافة، المثبّت) قيد الإكمال والاختبار على
> ويندوز؛ إن لم تجد زرًا مذكورًا هنا في نسختك، فهو لم يصل إليها بعد.
>
> Note: this guide describes PhantomDM's full planned feature set. Some
> parts (UI, browser extension, installer) are still being finished and
> verified on Windows; if a button mentioned here is missing in your
> build, it has not reached it yet.

---

# العربية

## ما هو PhantomDM؟

PhantomDM مدير تنزيلات لويندوز: ينزّل الملفات بعدة اتصالات متوازية
لتسريع التنزيل، ويمكنك إيقاف التنزيل مؤقتًا واستئنافه حتى بعد إغلاق
البرنامج أو إعادة تشغيل الجهاز، وتنظيم التنزيلات في قائمة وتصنيفات،
وتحديد سرعة التنزيل، وجدولة التنزيلات في أوقات معينة، والتقاط
التنزيلات والوسائط من المتصفح. البرنامج يعمل محليًا بالكامل: لا حساب،
لا إعلانات، ولا تُرسل بياناتك إلى أي مكان.

## التثبيت

1. شغّل ملف التثبيت `PhantomDM-Setup-<version>.exe` واتبع الخطوات.
   يُثبَّت البرنامج في `Program Files` ويُنشأ اختصار في قائمة ابدأ،
   ويمكنك اختيار اختصار على سطح المكتب وتشغيل البرنامج بعد التثبيت.
2. بياناتك (الإعدادات وقائمة التنزيلات والسجل) تُحفظ في
   `%LocalAppData%\PhantomDM`، وتبقى عند التحديث. عند إلغاء التثبيت
   سيسألك البرنامج إن كنت تريد الاحتفاظ بها أم حذفها نهائيًا.
3. لتفعيل إضافة المتصفح، راجع قسم «إضافة المتصفح» بالأسفل.

## إضافة تنزيل

- اضغط زر **إضافة تنزيل** والصق رابط الملف، أو اسحب الرابط وأفلته في
  نافذة البرنامج، أو انسخ رابطًا وسيقترح البرنامج تنزيله.
- سيعرض البرنامج اسم الملف وحجمه إن أتاحهما الخادم، ويمكنك اختيار
  مجلد الحفظ والتصنيف وعدد الاتصالات قبل البدء.
- أثناء التنزيل ترى التقدم والسرعة والوقت المتبقي التقديري. أزرار
  **إيقاف مؤقت / استئناف / إلغاء / إعادة محاولة** متاحة لكل تنزيل.
- الاستئناف آمن: إذا تغيّر الملف على الخادم منذ بدء التنزيل، يرفض
  البرنامج دمج الأجزاء القديمة بالجديدة ويخبرك، بدل إنتاج ملف تالف.
- لا يُسمّى الملف باسمه النهائي إلا بعد اكتمال التنزيل والتحقق من
  حجمه؛ أثناء التنزيل يحمل الامتداد `.part`.

## قائمة الانتظار (Queue)

- ضع عدة تنزيلات في القائمة وسيشغّلها البرنامج بالترتيب، بعدد
  التنزيلات المتزامنة الذي تحدده في الإعدادات.
- يمكنك إعادة ترتيب القائمة (تقديم/تأخير)، وإيقاف القائمة كلها
  واستئنافها، وتحديد ما يحدث عند انتهاء القائمة (لا شيء، إغلاق
  البرنامج، إيقاف تشغيل الجهاز إن فعّلت ذلك صراحة).

## محدّد السرعة (Speed Limiter)

- حدّد سرعة قصوى إجمالية (بالكيلوبايت/ثانية) حتى لا يستهلك التنزيل
  كل اتصالك أثناء العمل أو اللعب، ويمكن تفعيله وإيقافه بسرعة من
  الشريط العلوي أو أيقونة علبة النظام.
- يمكن أيضًا جدولة حدّ مختلف في أوقات معينة (انظر الجدولة).

## الجدولة (Scheduler)

- أنشئ مهمة مجدولة: بدء القائمة أو إيقافها، أو تفعيل محدّد السرعة،
  في وقت محدد مرة واحدة أو بتكرار يومي/أسبوعي.
- يجب أن يكون البرنامج يعمل (ولو مصغّرًا في علبة النظام) وقت التنفيذ؛
  لا يوقظ البرنامج الجهاز من النوم ما لم تفعّل ذلك في ويندوز نفسه.

## التصنيفات (Categories)

- يُصنَّف كل تنزيل تلقائيًا حسب نوعه (فيديو، صوت، مستندات، برامج،
  ملفات مضغوطة، صور، أخرى)، ويمكنك إنشاء تصنيفاتك الخاصة وربط كل
  تصنيف بمجلد حفظ وامتدادات معينة.
- التصنيف يحدد مجلد الحفظ الافتراضي، ويمكنك دائمًا تغييره لكل تنزيل.

## إضافة المتصفح

الإضافة متاحة لكروم وإيدج وفايرفوكس، وتتواصل مع البرنامج محليًا فقط.

- **التقاط التنزيلات:** عندما تبدأ تنزيل ملف من المتصفح، يمكن للإضافة
  أن تسألك أو ترسله دائمًا أو لا تتدخل أبدًا (من صفحة خيارات الإضافة).
  إن لم يكن PhantomDM يعمل أو لم يرد، يكمل المتصفح التنزيل بنفسه
  كالمعتاد — لا يضيع أي تنزيل.
- **زر الوسائط العائم:** عند اكتشاف فيديو أو صوت في صفحة، يظهر زر
  صغير «PhantomDM» أسفل الصفحة؛ اضغطه لعرض قائمة الوسائط المكتشفة
  وتنزيل ما تختاره. الحجم والجودة يظهران فقط إن كانا معروفين فعلًا،
  لا نخمّنهما. يمكنك إخفاء الزر في موقع معين من اللوحة نفسها.
- **قائمة الزر الأيمن:** «Download with PhantomDM» على الروابط
  والوسائط، وتنزيل كل روابط الصفحة أو الروابط المحددة، وتنزيل
  الصور/الفيديوهات في الصفحة، وفتح «مفتش الوسائط».
- **نافذة الإضافة (Popup):** تعرض وسائط التبويب الحالي، ومفتاح تفعيل
  الالتقاط لهذا الموقع، وحالة الاتصال بالبرنامج، و«جامع الروابط»
  لاختيار روابط الصفحة حسب نوعها وإرسال المحدد.
- **الخيارات:** وضع الالتقاط، حد أدنى لحجم الملف، وقائمتا سماح/حظر
  للمواقع.
- التثبيت الحالي للإضافة يدوي (وضع المطوّر) إلى أن تُنشر في متاجر
  المتصفحات؛ الخطوات في `browser-extensions/README.md`.

## مفتش الوسائط (Media Inspector)

عند اختيار «Open Media Inspector» تُرسَل الوسائط المكتشفة في الصفحة
إلى البرنامج، فيعرضها مجمّعة (فيديو، صوت منفصل، ترجمة، بث HLS/DASH)
لتختار ما تريد تنزيله وبأي جودة متاحة فعلًا. إن لم يكن البرنامج
يعمل، تُحفظ القائمة في صندوق وارد محلي وتظهر عند تشغيله.

**حدود صريحة:** المحتوى المحمي بـ DRM (مثل منصات البث المدفوعة)
أو المشفّر يُرفض ولا يُنزَّل؛ لا يوجد في PhantomDM أي تجاوز لحماية أو
جدار دفع أو قيود وصول. نزّل فقط ما يسمح به الموقع وحقوقك.

## التحقق من سلامة الملف (Hash)

- عند إضافة تنزيل يمكنك إدخال بصمة SHA-256 المتوقعة إن نشرها مصدر
  الملف؛ بعد اكتمال التنزيل يتحقق البرنامج منها، وإن اختلفت يُبقي
  الملف بامتداد `.part` ويحذّرك بدل تسليمك ملفًا مشكوكًا فيه.
- يمكنك أيضًا حساب بصمة أي ملف مكتمل من خصائص التنزيل ومقارنتها.

## الاستيراد والتصدير

- صدّر قائمة تنزيلاتك وإعداداتك إلى ملف للنسخ الاحتياطي أو النقل
  لجهاز آخر، واستوردها من القائمة نفسها. الروابط المصدّرة قد تحتوي
  على روابط موقّعة منتهية الصلاحية؛ عندها سيفشل التنزيل بخطأ واضح
  من الخادم.

## الإعدادات

أهم ما ستجده: مجلد الحفظ الافتراضي، عدد الاتصالات لكل تنزيل (حتى
64، والافتراضي 8)، عدد التنزيلات المتزامنة، محدّد السرعة، اللغة
(عربي/إنجليزي مع اتجاه RTL)، المظهر الفاتح/الداكن، التشغيل مع
ويندوز، التصغير إلى علبة النظام، والإشعارات عند اكتمال التنزيل.

## علبة النظام (System Tray)

عند التصغير يبقى البرنامج في علبة النظام بجانب الساعة؛ من أيقونته
يمكنك إظهار النافذة، بدء/إيقاف القائمة، تفعيل محدّد السرعة، أو
الخروج نهائيًا. إغلاق النافذة لا يوقف التنزيلات ما لم تختر الخروج.

## استكشاف الأخطاء

- **«PhantomDM not reachable» في الإضافة:** تأكد أن البرنامج مثبّت،
  ثم أعد تشغيل المتصفح. في كروم/إيدج مع التثبيت اليدوي للإضافة، يجب
  أن يطابق معرّف الإضافة ما في ملف المضيف (راجع
  `browser-extensions/README.md`).
- **خطأ 403/404:** الرابط غير متاح أو منتهي الصلاحية من المصدر؛
  انسخ رابطًا جديدًا من الصفحة الأصلية.
- **خطأ 429:** الخادم يطلب التمهل؛ يعيد البرنامج المحاولة تلقائيًا
  مع انتظار متزايد، ويمكنك تقليل عدد الاتصالات.
- **الاستئناف يبدأ من الصفر:** بعض الخوادم لا تدعم الاستئناف
  (Range)؛ عندها لا مفر من البدء من جديد، وسيخبرك البرنامج.
- **سجل الأخطاء:** ملفات السجل في `%LocalAppData%\PhantomDM\logs`
  (إن وُجد المجلد في نسختك). السجل لا يحتوي روابط كاملة ولا كلمات
  مرور ولا كوكيز — أسماء خوادم وأكواد حالة فقط — فيمكن إرفاقه عند
  طلب المساعدة.

## الخصوصية

لا حسابات، لا تتبّع، لا إعلانات، ولا تُرسل سجلات تنزيلك لأي جهة.
الإضافة لا تجمع سجل تصفحك ولا تقرأ الكوكيز، وتتواصل فقط مع برنامج
PhantomDM على جهازك. كل بياناتك في `%LocalAppData%\PhantomDM` وتحت
سيطرتك، ويمكن حذفها عند إلغاء التثبيت.

---

# English

## What is PhantomDM?

PhantomDM is a download manager for Windows: it downloads files over
several parallel connections for speed, lets you pause and resume even
after closing the program or restarting the PC, organizes downloads in
a queue and categories, limits speed, schedules downloads, and captures
downloads and media from your browser. It runs entirely locally: no
account, no ads, and your data is never sent anywhere.

## Installation

1. Run `PhantomDM-Setup-<version>.exe` and follow the wizard. The app
   installs to `Program Files` with a Start-menu shortcut; a desktop
   shortcut and launch-after-install are optional.
2. Your data (settings, download list, history) lives in
   `%LocalAppData%\PhantomDM` and survives upgrades. On uninstall you
   are asked whether to keep it or delete it permanently.
3. For the browser extension, see "Browser extension" below.

## Adding a download

- Click **Add download** and paste a file URL, drag a link onto the
  window, or copy a link and accept the program's suggestion.
- PhantomDM shows the file name and size when the server provides them;
  you can choose the save folder, category, and connection count first.
- While downloading you see progress, speed, and estimated time left.
  **Pause / Resume / Cancel / Retry** are available per download.
- Resume is safe: if the file changed on the server since you started,
  PhantomDM refuses to merge old and new bytes and tells you, instead
  of producing a corrupt file.
- The file gets its final name only after completion and size
  verification; while downloading it carries a `.part` extension.

## Queue

- Put several downloads in the queue and they run in order, with the
  number of simultaneous downloads you set in Settings.
- Reorder the queue, pause/resume it as a whole, and choose what
  happens when it finishes (nothing, close the app, or shut down the
  PC only if you explicitly enable that).

## Speed limiter

- Cap the total download speed (KB/s) so downloads do not consume your
  whole connection while you work or play; toggle it quickly from the
  toolbar or tray icon.
- A different limit can be scheduled for certain hours (see Scheduler).

## Scheduler

- Create scheduled tasks: start/stop the queue or enable the speed
  limiter at a set time, once or repeating daily/weekly.
- The app must be running (minimized to the tray is fine) at that time;
  it does not wake the PC from sleep unless Windows itself is set to.

## Categories

- Downloads are classified automatically (Video, Audio, Documents,
  Programs, Archives, Images, Other); you can add your own categories
  with their own save folder and file extensions.
- The category sets the default save folder; you can always override it
  per download.

## Browser extension

Available for Chrome, Edge, and Firefox; it talks only to the app on
your own PC.

- **Download capture:** when you start a browser download, the extension
  can ask each time, always hand it to PhantomDM, or never interfere
  (set in the extension options). If PhantomDM is not running or does
  not reply, the browser simply downloads the file itself — nothing is
  lost.
- **Floating media button:** when video/audio is detected on a page, a
  small "PhantomDM" button appears; click it to list detected media and
  download what you choose. Size and quality are shown only when
  actually known — never guessed. You can hide the button per site.
- **Right-click menu:** "Download with PhantomDM" on links and media,
  download all/selected links, download images/videos on the page, and
  Open Media Inspector.
- **Popup:** media on the current tab, per-site capture toggle, app
  connection status, and the link grabber (collect page links, filter
  by type, send the selected ones).
- **Options:** capture mode, minimum file size, site allow/block lists.
- Installation is currently manual (developer mode) until store
  listings exist; steps are in `browser-extensions/README.md`.

## Media Inspector

"Open Media Inspector" sends the page's detected media to the app,
which shows it grouped (video, separate audio, subtitles, HLS/DASH
streams) so you can pick what to download and which actually-available
quality. If the app is not running, the list is kept in a local inbox
and shown when it starts.

**Honest limits:** DRM-protected content (e.g. paid streaming services)
and encrypted streams are refused, not downloaded. PhantomDM contains
no DRM, paywall, or access-control bypass. Download only what the site
and your rights permit.

## Hash verification

- When adding a download you can enter an expected SHA-256 hash if the
  source publishes one; after completion PhantomDM verifies it, and on
  mismatch keeps the `.part` file and warns you instead of handing over
  a suspect file.
- You can also compute a completed file's hash from its properties.

## Import / export

- Export your download list and settings to a file for backup or moving
  to another PC, and import from the same menu. Exported links may
  include expired signed URLs; those downloads will fail with a clear
  server error.

## Settings

Highlights: default save folder, connections per download (up to 64,
default 8), simultaneous downloads, speed limiter, language
(Arabic/English with RTL), light/dark theme, start with Windows,
minimize to tray, and completion notifications.

## System tray

Minimized, PhantomDM stays in the system tray by the clock; its icon
menu shows the window, starts/stops the queue, toggles the speed
limiter, or exits completely. Closing the window does not stop
downloads unless you choose Exit.

## Troubleshooting

- **"PhantomDM not reachable" in the extension:** make sure the app is
  installed, then restart the browser. For unpacked Chrome/Edge
  installs, the extension ID must match the native-host manifest (see
  `browser-extensions/README.md`).
- **403/404 errors:** the link is unavailable or expired at the source;
  copy a fresh link from the original page.
- **429 errors:** the server asks to slow down; PhantomDM retries with
  increasing waits automatically, and you can reduce connection count.
- **Resume restarts from zero:** some servers do not support resuming
  (Range requests); starting over is then unavoidable, and the app
  tells you.
- **Error log:** log files live in `%LocalAppData%\PhantomDM\logs`
  (when present in your build). Logs contain no full URLs, passwords,
  or cookies — host names and status codes only — so they are safe to
  attach when asking for help.

## Privacy

No accounts, no tracking, no ads, and your download history is never
sent anywhere. The extension collects no browsing history, reads no
cookies, and communicates only with PhantomDM on your PC. All your data
is in `%LocalAppData%\PhantomDM`, under your control, and can be deleted
on uninstall.
