"""Optional Arabic interface with a right-to-left layout.

English is the source text. Text without a translation stays in English.
"""
from PySide6.QtCore import QEvent, QObject, Qt
from PySide6.QtWidgets import (QAbstractButton, QGroupBox, QLabel, QLineEdit,
                               QListWidget, QMenu, QWidget)

AR = {
    'Scheduled tasks': 'المهام المجدولة',
    'Scheduled tasks…': 'المهام المجدولة…',
    'Tasks run every day while AeroPilot is open and the computer is awake.': 'تُنفّذ المهام يوميًا ما دام AeroPilot مفتوحًا والحاسوب غير نائم.',
    'What should AeroPilot do?': 'ماذا يفعل AeroPilot؟',
    'Add': 'إضافة',
    'Delete selected': 'حذف المحدد',
    'Could not save the task.': 'تعذّر حفظ المهمة.',
    'Observing': 'يراقب',
    'Expand activity controls': 'توسيع أدوات النشاط',
    'Workspace': 'مساحة العمل',
    'Pause': 'إيقاف مؤقت',
    'Stop task': 'إيقاف المهمة',
    'Ask AeroPilot': 'اسأل AeroPilot',
    'Type a task, or record it': 'اكتب مهمة أو سجّلها صوتيًا',
    'Record': 'تسجيل',
    'Send': 'إرسال',
    'Stop': 'إيقاف',
    'Transcribing…': 'جارٍ تحويل الصوت إلى نص…',
    'Finish': 'إنهاء',
    'Recording… press Finish when done.': 'جارٍ التسجيل… اضغط «إنهاء» عند الانتهاء.',
    'Check the text, then press Send.': 'راجع النص ثم اضغط «إرسال».',
    'Turn on microphone audio in Settings → Voice first.': 'فعّل صوت الميكروفون أولًا من الإعدادات ← الصوت.',
    'Pair Chrome extension': 'ربط إضافة Chrome',
    'Copy code': 'نسخ الرمز',
    'Waiting for the extension to pair…': 'بانتظار ربط الإضافة…',
    'Cancel': 'إلغاء',
    'Chrome extension paired. Save Settings to keep this pairing.': 'تم ربط الإضافة. احفظ الإعدادات للإبقاء على الربط.',
    'Pairing code expired. Start pairing again to get a new code.': 'انتهت صلاحية الرمز. أعد الربط للحصول على رمز جديد.',
    'Working…': 'جارٍ العمل…',
    'Thinking': 'يفكّر',
    'Working': 'يعمل',
    'Idle': 'خامل',
    'Ready': 'جاهز',
    'A task is already running.': 'توجد مهمة قيد التنفيذ.',
    'Error': 'خطأ',
    'Microphone sharing is off in Settings': 'مشاركة الميكروفون متوقفة في الإعدادات',
    'No Gemini key is saved for the active provider': 'لا يوجد مفتاح Gemini محفوظ للمزوّد الحالي',
    'Listening': 'يستمع',
    'The task engine did not start': 'لم يبدأ محرك المهام',
    'AeroPilot could not start': 'تعذّر تشغيل AeroPilot',
    'Windows-MCP task needs review; inspect the target app': 'المهمة تحتاج إلى مراجعة، افحص التطبيق المستهدف',
    'Windows-MCP task ended; verify the visible result': 'انتهت المهمة، تحقّق من النتيجة على الشاشة',
    'Set up AeroPilot': 'إعداد AeroPilot',
    'Welcome to AeroPilot': 'مرحبًا بك في AeroPilot',
    'System readiness': 'جاهزية النظام',
    'Screen observation': 'مراقبة الشاشة',
    'Allow local screen observation': 'السماح بمراقبة الشاشة محليًا',
    'Allow screenshots and window titles to be sent to the selected provider': 'السماح بإرسال لقطات الشاشة وعناوين النوافذ إلى المزوّد المختار',
    'Workspace and settings menu': 'قائمة مساحة العمل والإعدادات',
    'Expand workspace': 'توسيع مساحة العمل',
    'Update available.': 'يتوفر تحديث.',
    'You are up to date.': 'لديك أحدث إصدار.',
    'Settings': 'الإعدادات',
    'Ask or tell AeroPilot…': 'اسأل AeroPilot أو اطلب منه…',
    'Toggle microphone': 'تشغيل أو إيقاف الميكروفون',
    'Send task': 'إرسال المهمة',
    'Pause or resume task': 'إيقاف المهمة مؤقتًا أو استئنافها',
    'Deny': 'رفض',
    'Allow': 'سماح',
    'Off': 'متوقف',
    'Waiting for approval': 'بانتظار الموافقة',
    'Action needs confirmation': 'الإجراء يحتاج إلى تأكيد',
    'Retry': 'إعادة المحاولة',
    'Microphone consent': 'إذن الميكروفون',
    'Connecting to Gemini Live': 'جارٍ الاتصال بـ Gemini Live',
    'Stopped': 'متوقف',
    'Stop the Live session before changing Settings.': 'أوقف الجلسة الصوتية قبل تغيير الإعدادات.',
    'Settings saved': 'تم حفظ الإعدادات',
    'AeroPilot message': 'رسالة من AeroPilot',
    'Resume': 'استئناف',
    'Gemini Live did not start': 'لم يبدأ Gemini Live',
    'Answer received': 'وصل الرد',
    'Start': 'بدء',
    'AeroPilot could not save these settings. Check the app-data folder permissions.': 'تعذّر حفظ الإعدادات. تحقّق من صلاحيات مجلد بيانات التطبيق.',
    'Target window': 'النافذة المستهدفة',
    'Turn on': 'تشغيل',
    'Show preview': 'عرض المعاينة',
    'Observation off': 'المراقبة متوقفة',
    'Timeline': 'التسلسل الزمني',
    'Plan': 'الخطة',
    'Log': 'السجل',
    'Local workflow test': 'اختبار محلي',
    'Start microphone': 'تشغيل الميكروفون',
    'Auto-send': 'إرسال تلقائي',
    'Ready for a task.': 'جاهز لمهمة.',
    'Describe a task or ask about your screen…': 'صف مهمة أو اسأل عن شاشتك…',
    'Push to talk': 'اضغط للتحدث',
    'Live voice': 'صوت مباشر',
    'Press Esc twice to stop': 'اضغط Esc مرتين للإيقاف',
    'Desktop · all displays': 'سطح المكتب · كل الشاشات',
    'Review needed': 'تحتاج إلى مراجعة',
    'Show AeroPilot': 'إظهار AeroPilot',
    'Quit': 'خروج',
    'Screen': 'الشاشة',
    'Activity': 'النشاط',
    'Send attachments': 'إرسال المرفقات',
    'Paused': 'متوقف مؤقتًا',
    'Manual control': 'تحكم يدوي',
    'Stopping': 'جارٍ الإيقاف',
    'Clear conversation': 'مسح المحادثة',
    'Speaking': 'يتحدث',
    'Voice error': 'خطأ في الصوت',
    'Setup needed': 'الإعداد مطلوب',
    'Replanning': 'إعادة التخطيط',
    'Attachment': 'مرفق',
    'Refresh to list models for the selected provider.': 'اضغط تحديث لعرض موديلات المزوّد المختار.',
    'Refresh models': 'تحديث الموديلات',
    'Use model': 'استخدام الموديل',
    'Cancel operation': 'إلغاء العملية',
    'Loading model catalog…': 'جارٍ تحميل قائمة الموديلات…',
    'Enter a provider endpoint first.': 'أدخل عنوان المزوّد أولًا.',
    'Model selected. Save settings to apply.': 'تم اختيار الموديل. احفظ الإعدادات للتطبيق.',
    'Stopping…': 'جارٍ الإيقاف…',
    'Copy': 'نسخ',
    'Copied': 'تم النسخ',
    'Close explanation': 'إغلاق الشرح',
    'Provider profile': 'ملف المزوّد',
    'Optional session key': 'مفتاح للجلسة (اختياري)',
    'Model capabilities': 'قدرات الموديل',
    'Done': 'تم',
    'Test connection': 'اختبار الاتصال',
    'Discover models': 'البحث عن الموديلات',
    'Model ID can be entered manually.': 'يمكن كتابة معرّف الموديل يدويًا.',
    'Connecting…': 'جارٍ الاتصال…',
    'Unknown': 'غير معروف',
    'Supported': 'مدعوم',
    'Unsupported': 'غير مدعوم',
    'Main provider': 'المزوّد الرئيسي',
    'AeroPilot settings': 'إعدادات AeroPilot',
    'Check for updates': 'البحث عن تحديثات',
    'Save settings': 'حفظ الإعدادات',
    'Appearance': 'المظهر',
    'Adjust animations and visual motion.': 'ضبط الحركات والمؤثرات البصرية.',
    'Reduce motion': 'تقليل الحركة',
    'Performance': 'الأداء',
    'Adjust observation frequency independently of model requests.': 'ضبط معدل المراقبة بشكل مستقل عن طلبات الموديل.',
    'Profile': 'الوضع',
    'Profiles': 'الملفات',
    'Observation interval': 'الفاصل بين اللقطات',
    'Open safe task diagnostics': 'فتح تشخيص المهام',
    'Model': 'الموديل',
    'Models': 'الموديلات',
    'Pick a provider and a model, then enter your key.': 'اختر المزوّد والموديل، ثم أدخل مفتاحك.',
    'Optional model ID': 'معرّف الموديل (اختياري)',
    'Enable Gemini model routing': 'تفعيل توزيع موديلات Gemini',
    'Verify completed tasks with Gemini': 'التحقق من المهام المكتملة باستخدام Gemini',
    'Enter API key': 'أدخل مفتاح API',
    'Provider': 'المزوّد',
    'Endpoint': 'العنوان',
    'Fallback model': 'الموديل الاحتياطي',
    'API key': 'مفتاح API',
    'Choose model from list': 'اختر من القائمة',
    'Vision transport': 'طريقة إرسال الصور',
    'Realtime model': 'موديل الوقت الفعلي',
    'Gemini vision model': 'موديل Gemini للرؤية',
    'Gemini reasoning model': 'موديل Gemini للتفكير',
    'Gemini verification model': 'موديل Gemini للتحقق',
    'Gemini Live model': 'موديل Gemini Live',
    'Show advanced options': 'إظهار الخيارات المتقدمة',
    'Observation': 'المراقبة',
    'Choose what the assistant can see and share.': 'اختر ما يمكن للمساعد رؤيته ومشاركته.',
    'Allow images and window titles to be sent to the provider': 'السماح بإرسال الصور وعناوين النوافذ إلى المزوّد',
    'Test local capture': 'اختبار التقاط الشاشة',
    'Voice': 'الصوت',
    'Set the input device and speech preferences.': 'اضبط جهاز الإدخال وخيارات الكلام.',
    'Allow microphone audio while the microphone is active': 'السماح بإرسال الصوت عند تشغيل الميكروفون',
    'Read replies using installed Windows voices': 'قراءة الردود بأصوات Windows المثبتة',
    'Speech provider': 'مزوّد الصوت',
    'Speech model': 'موديل الصوت',
    'Server URL': 'عنوان الخادم',
    'Leave blank to keep the saved key': 'اتركه فارغًا للإبقاء على المفتاح المحفوظ',
    'Browse': 'استعراض',
    'Local model': 'الموديل المحلي',
    'Automatic': 'تلقائي',
    'Input device': 'جهاز الإدخال',
    'Test microphone': 'اختبار الميكروفون',
    'Controls': 'التحكم',
    'Set action speed and review preferences.': 'اضبط سرعة التنفيذ وتفضيلاتك.',
    'Check for updates on startup': 'البحث عن تحديثات عند التشغيل',
    'Start AeroPilot with Windows': 'تشغيل AeroPilot مع Windows',
    'Image width': 'عرض الصورة',
    'Maximum steps': 'أقصى عدد للخطوات',
    'Transient recovery attempts': 'محاولات الاستعادة',
    'Cursor speed': 'سرعة المؤشر',
    'Requests per minute': 'الطلبات في الدقيقة',
    'Recording…': 'جارٍ التسجيل…',
    'Test again': 'اختبار مرة أخرى',
    'Screenshots are processed in memory. Provider requests may incur charges.': 'تُعالج لقطات الشاشة في الذاكرة. قد تترتب رسوم على طلبات المزوّد.',
    'API keys are stored securely in Windows Credential Manager. Environment variables are also supported.': 'تُحفظ المفاتيح بأمان في مدير بيانات اعتماد Windows. ويمكن استخدام متغيرات البيئة أيضًا.',
    'AeroPilot asks before running a terminal command, and before actions it recognizes as deleting, buying, sending, subscribing or installing. It can miss some. Other actions run without asking. Stop, Esc twice, or Ctrl+Alt+Shift+F12 halts automation immediately.': 'يطلب AeroPilot موافقتك قبل أوامر الطرفية والأفعال التي يتعرّف عليها كحذف أو شراء أو إرسال أو اشتراك أو تثبيت، وقد يفوته بعضها. بقية الأفعال تُنفّذ دون سؤال. زر الإيقاف أو Esc مرتين أو Ctrl+Alt+Shift+F12 يوقف التنفيذ فورًا.',
    'Windows did not allow changing the startup option.': 'لم يسمح Windows بتغيير خيار بدء التشغيل.',
    'AeroPilot update available': 'يتوفر تحديث لـ AeroPilot',
    'Open release page': 'فتح صفحة الإصدار',
    'What should we do?': 'ماذا نفعل؟',
    'Type a task, or ask about your screen.': 'اكتب مهمة أو اسأل عن شاشتك.',
    'Desktop preview': 'معاينة سطح المكتب',
    'Exit fullscreen': 'الخروج من ملء الشاشة',
    'Session history': 'سجل الجلسة',
    'Close': 'إغلاق',
    'Show step details': 'عرض تفاصيل الخطوات',
    'No active task': 'لا توجد مهمة نشطة',
    'Steps will appear here when a task starts.': 'ستظهر الخطوات هنا عند بدء المهمة.',
}

_filter = None


def tr(text):
    return AR.get(text, text)


def _patch(cls, name):
    original = getattr(cls, name)

    def setter(self, text, *args):
        return original(self, tr(text), *args)

    setattr(cls, name, setter)


class _Translator(QObject):
    """Translate text that was set in a constructor, when the widget appears."""

    def eventFilter(self, widget, event):
        if event.type() in (QEvent.Type.Polish, QEvent.Type.Show) and isinstance(widget, QWidget):
            if isinstance(widget, (QLabel, QAbstractButton)):
                widget.setText(widget.text())
            if isinstance(widget, QLineEdit):
                widget.setPlaceholderText(widget.placeholderText())
            if isinstance(widget, QGroupBox):
                widget.setTitle(tr(widget.title()))
            if isinstance(widget, QListWidget):
                for i in range(widget.count()):
                    widget.item(i).setText(tr(widget.item(i).text()))
            if isinstance(widget, QMenu):
                for action in widget.actions():
                    action.setText(tr(action.text()))
            if widget.toolTip():
                widget.setToolTip(widget.toolTip())
            if widget.windowTitle():
                widget.setWindowTitle(widget.windowTitle())
        return False


def install(app, language):
    """Call once, before any window is built. English needs no changes."""
    global _filter
    if language != "ar" or _filter is not None:
        return
    for cls, name in ((QLabel, "setText"), (QAbstractButton, "setText"),
                      (QLineEdit, "setPlaceholderText"), (QWidget, "setToolTip"),
                      (QWidget, "setWindowTitle")):
        _patch(cls, name)
    app.setLayoutDirection(Qt.LayoutDirection.RightToLeft)
    _filter = _Translator(app)
    app.installEventFilter(_filter)
