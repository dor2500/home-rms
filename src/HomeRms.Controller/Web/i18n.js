// Home RMS web console: English / Hebrew (עברית) strings. English is the source text; a string
// without a Hebrew entry stays English. Entries with {0}, {1}… also match text built at runtime
// ("Deploy 3 app(s) to 2 endpoint(s)"). Language: ?lang=he|en, else the saved choice, else the browser.
'use strict';

(() => {
  const HE = {
    // ---- Shell / navigation
    'Home RMS': 'Home RMS',
    'Web console': 'קונסולת רשת',
    'Overview': 'סקירה כללית',
    'Endpoints': 'מחשבים',
    'Endpoint': 'מחשב',
    'Deploy': 'התקנת תוכנות',
    'Sign in': 'התחבר',
    'Sign out': 'התנתק',
    'Central Hub': 'השרת המרכזי (Hub)',
    'Hub {0}': 'Hub {0}',
    'Language': 'שפה',
    'Navigation': 'ניווט',
    'Sections': 'חלקים',
    'Light theme': 'ערכת נושא בהירה',
    'Dark theme': 'ערכת נושא כהה',
    'Your home, your consent': 'הבית שלך, בהסכמה שלך',

    // ---- Home (connect-first), devices, settings, remote view
    'Home': 'בית',
    'Devices': 'מכשירים',
    'Fleet': 'צי המחשבים',
    'Settings': 'הגדרות',
    'Connect': 'התחבר',
    'Connect to {0}': 'התחבר אל {0}',
    'Add to favourites': 'הוסף למועדפים',
    'Remove from favourites': 'הסר מהמועדפים',
    'Connected': 'בחיבור פעיל',
    'Connect to a computer in your home': 'התחברות למחשב בבית שלך',
    'Connect to a computer': 'התחברות למחשב',
    'Enter computer name or address': 'הזן שם מחשב או כתובת',
    'Computer name or address': 'שם מחשב או כתובת',
    'Type the name or address of a saved computer, or pick one below.': 'הקלד שם או כתובת של מחשב שמור, או בחר אחד מהרשימה למטה.',
    'Favourites': 'מועדפים',
    'Recent sessions': 'חיבורים אחרונים',
    'All devices': 'כל המכשירים',
    'No saved computer matches "{0}". Add it in Home RMS Controller first.': 'אין מחשב שמור שתואם ל-"{0}". הוסף אותו קודם ב-Home RMS Controller.',
    '{0} of {1} computers online': '{0} מתוך {1} מחשבים מחוברים',
    'Star a computer to pin it here.': 'סמן מחשב בכוכב כדי להצמיד אותו כאן.',
    'Last session': 'חיבור אחרון',
    'Computers you connect to appear here.': 'המחשבים שתתחבר אליהם יופיעו כאן.',
    '{0} unread alert(s)': '{0} התראות שלא נקראו',
    'Open Fleet': 'פתח את צי המחשבים',
    'Preferences for this browser': 'העדפות לדפדפן הזה',
    'Appearance': 'מראה',
    'Theme': 'ערכת נושא',
    'Aurora dark or Aurora Light.': 'Aurora כהה או Aurora בהירה.',
    'Dark': 'כהה',
    'Light': 'בהירה',
    'Remote view': 'תצוגה מרחוק',
    'Refresh every': 'רענון כל',
    'How often a new screen frame is requested.': 'באיזו תדירות מתבקשת תמונת מסך חדשה.',
    'Start live view automatically': 'התחל תצוגה חיה אוטומטית',
    'Default view': 'תצוגת ברירת מחדל',
    'Fit to window': 'התאם לחלון',
    'Actual size': 'גודל מקורי',
    'Hub': 'Hub',
    'Signed in as': 'מחובר בתור',
    'Ends the session in this browser.': 'מסיים את ההתחברות בדפדפן הזה.',
    'Tools': 'כלים',
    'Clear': 'נקה',
    'Clears recent sessions, favourites and screen thumbnails stored in this browser.': 'מוחק את החיבורים האחרונים, המועדפים ותמונות המסך הממוזערות שנשמרו בדפדפן הזה.',
    'Clear local history?': 'לנקות את ההיסטוריה המקומית?',
    'Recent sessions, favourites and screen thumbnails are removed from this browser.': 'החיבורים האחרונים, המועדפים ותמונות המסך הממוזערות יימחקו מהדפדפן הזה.',
    'Local history cleared.': 'ההיסטוריה המקומית נוקתה.',
    'Back': 'חזרה',
    'Connecting…': 'מתחבר…',
    'The person at the computer may need to allow screen sharing first.': 'ייתכן שמי שיושב ליד המחשב יצטרך לאשר קודם את שיתוף המסך.',
    'Try again': 'נסה שוב',
    'Pause': 'השהה',
    'Resume': 'המשך',
    'Paused': 'מושהה',
    'Refresh now': 'רענן עכשיו',
    'Full screen': 'מסך מלא',
    'Full screen is not available here.': 'מסך מלא אינו זמין כאן.',
    'Details': 'פרטים',
    'View only': 'צפייה בלבד',
    'The web console shows the screen only. Keyboard, mouse and clipboard control stay in Home RMS Controller.':
      'קונסולת הרשת מציגה את המסך בלבד. שליטה במקלדת, בעכבר ובלוח ההעתקה נשארת ב-Home RMS Controller.',
    'Disconnect': 'התנתק מהמחשב',
    'Remote session': 'חיבור מרחוק',
    '{0} s': '{0} שנ׳',

    // ---- Sign-in
    'Access key or 2FA code': 'מפתח גישה או קוד אימות דו-שלבי',
    'Enter the hub access key (Controller: About / Server & PKI) or a 6-digit 2FA or backup code.':
      'הזן את מפתח הגישה ל-Hub (בקונסולה: אודות / שרת ו-PKI) או קוד אימות בן 6 ספרות או קוד גיבוי.',
    'Keep me signed in on this device': 'השאר אותי מחובר במכשיר הזה',
    'You are signed out.': 'התנתקת.',
    'Sign-in failed.': 'ההתחברות נכשלה.',
    'Sign-in required.': 'נדרשת התחברות.',
    'The hub is not reachable.': 'אין חיבור ל-Hub.',
    'Network error': 'שגיאת רשת',

    // ---- Overview
    'Fleet status, live load and alerts': 'מצב המחשבים, עומס בזמן אמת והתראות',
    'Endpoints online': 'מחשבים מחוברים',
    'Fleet CPU': 'CPU כולל',
    'Fleet RAM': 'RAM כולל',
    'Unread alerts': 'התראות שלא נקראו',
    'Agents': 'סוכנים',
    'Busiest endpoints': 'המחשבים העמוסים ביותר',
    'Alerts': 'התראות',
    'Acknowledge all': 'אשר הכל',
    'No alerts. All quiet.': 'אין התראות. הכל שקט.',
    'No live telemetry yet. Agents stream CPU / RAM while they are online and paired.':
      'עדיין אין נתוני ביצועים. סוכנים שולחים CPU / RAM כשהם מחוברים ומצומדים.',
    'No live telemetry.': 'אין נתוני ביצועים חיים.',
    'Probing the fleet…': 'בודק את המחשבים…',
    'Scan / probe': 'סרוק / בדוק',
    'CRITICAL': 'קריטי',
    'WARNING': 'אזהרה',
    'INFO': 'מידע',
    ' ({0} Linux)': ' ({0} עם Linux)',

    // ---- Endpoints list
    'Saved endpoints of this Controller': 'המחשבים השמורים בקונסולה הזו',
    'Filter by name, address or OS…': 'סנן לפי שם, כתובת או מערכת הפעלה…',
    'Filter endpoints': 'סנן מחשבים',
    'All': 'הכל',
    'Online': 'מחובר',
    'Offline': 'מנותק',
    'Agent': 'סוכן',
    'Windows': 'Windows',
    'Linux': 'Linux',
    'Other': 'אחר',
    'No endpoint matches the filter.': 'אין מחשב שתואם לסינון.',
    'No endpoints saved yet. Add them in the Controller or run Scan LAN there.':
      'עדיין אין מחשבים שמורים. הוסף אותם בקונסולה או הרץ שם סריקת רשת.',
    'CPU {0}': 'CPU {0}',
    'connected': 'בחיבור פעיל',
    'online': 'מחובר',
    'offline': 'מנותק',
    'Last seen': 'נראה לאחרונה',
    'RAM {0}': 'RAM {0}',

    // ---- Endpoint page tabs
    'Screen': 'מסך',
    'Shell': 'שורת פקודה',
    'Files': 'קבצים',
    'Services': 'שירותים',
    'Scheduled tasks': 'משימות מתוזמנות',
    'Processes & apps': 'תהליכים ואפליקציות',
    'Hardware': 'חומרה',
    'Power': 'הפעלה',
    'Agent required': 'נדרש סוכן',
    'This endpoint looks offline; requests may time out.': 'נראה שהמחשב הזה מנותק; בקשות עלולות להיכשל.',
    'Nothing to manage on this endpoint type from the web console.': 'אין מה לנהל בסוג מחשב זה מקונסולת הרשת.',
    'No power actions for this endpoint type': 'אין פעולות הפעלה לסוג מחשב זה',

    // ---- Power
    'Wake': 'הער',
    'Restart': 'הפעל מחדש',
    'Shut down': 'כבה',
    'Sleep': 'שינה',
    'Lock': 'נעל',
    'Sign out user': 'נתק משתמש',
    'Cancel shutdown': 'בטל כיבוי',
    '{0}: {1}?': '{0}: {1}?',
    'This sends "{0}" to {1} ({2}) right away.': 'הפעולה "{0}" תישלח מיד אל {1} ({2}).',

    // ---- Screen
    'Snapshot': 'צילום מסך',
    'Auto refresh': 'רענון אוטומטי',
    'Refresh interval': 'מרווח רענון',
    'Snapshots are periodic JPEG frames (no remote control). The device may ask its user for consent first.':
      'צילומי המסך נשלחים מדי פעם כתמונות JPEG (ללא שליטה מרחוק). ייתכן שהמחשב יבקש קודם את אישור המשתמש.',
    'Screen of {0}': 'המסך של {0}',
    'No snapshot yet': 'עדיין אין צילום מסך',
    'Take a snapshot to see what is on the screen right now.': 'צלם את המסך כדי לראות מה מוצג בו כרגע.',
    'every {0} s': 'כל {0} שנ׳',
    'Snapshot {0} · {1}': 'צילום מסך {0} · {1}',

    // ---- Shell
    'Run': 'הרץ',
    'Running…': 'מריץ…',
    '(no output)': '(אין פלט)',
    'Run a {0} command': 'הרץ פקודת {0}',
    '{0} command or script (Ctrl+Enter to run)': 'פקודה או סקריפט {0} (Ctrl+Enter להרצה)',
    'Command': 'פקודה',
    'Output': 'פלט',
    'Quick commands': 'פקודות מהירות',
    'Recent': 'אחרונות',
    'Commands you run appear here.': 'הפקודות שתריץ יופיעו כאן.',
    'Live': 'בזמן אמת',
    '{0} · uptime {1} · {2} processes · refreshed {3}': '{0} · זמן פעילות {1} · {2} תהליכים · רוענן {3}',

    // ---- Files
    'Drive': 'כונן',
    'Go': 'עבור',
    'Upload': 'העלה',
    'Download': 'הורד',
    'New folder': 'תיקייה חדשה',
    'Rename': 'שנה שם',
    'Delete': 'מחק',
    'Name': 'שם',
    'Size': 'גודל',
    'Modified': 'שונה',
    'Type': 'סוג',
    'Folder': 'תיקייה',
    'Path': 'נתיב',
    'This folder is empty.': 'התיקייה ריקה.',
    'No drives reported.': 'לא דווחו כוננים.',
    'Folder created.': 'התיקייה נוצרה.',
    'Renamed.': 'השם שונה.',
    'Deleted.': 'נמחק.',
    'Uploaded': 'הועלה',
    'The file will be deleted.': 'הקובץ יימחק.',
    'The folder and everything inside it will be deleted.': 'התיקייה וכל מה שבתוכה יימחקו.',
    'Delete "{0}"?': 'למחוק את "{0}"?',
    'Rename "{0}"': 'שינוי שם "{0}"',
    'Downloads stream through the hub · uploads up to 2 GB': 'ההורדות עוברות דרך ה-Hub · העלאה עד 2GB',
    '{0}: uploads are limited to 2 GB.': '{0}: העלאה מוגבלת ל-2GB.',
    '{0} folders · {1} files': '{0} תיקיות · {1} קבצים',

    // ---- Services / tasks / processes
    'Filter services…': 'סנן שירותים…',
    'Filter tasks…': 'סנן משימות…',
    'Filter processes…': 'סנן תהליכים…',
    'Filter apps…': 'סנן אפליקציות…',
    'Filter…': 'סנן…',
    'Filter': 'סנן',
    'Loading services…': 'טוען שירותים…',
    'Loading scheduled tasks…': 'טוען משימות מתוזמנות…',
    'Collecting inventory…': 'אוסף מלאי…',
    'Loading…': 'טוען…',
    'Display name': 'שם תצוגה',
    'State': 'מצב',
    'Startup': 'הפעלה',
    'Start': 'הפעל',
    'Stop': 'עצור',
    'Enable': 'הפעל',
    'Disable': 'השבת',
    'Disabled': 'מושבת',
    'Running': 'פועל',
    'Task': 'משימה',
    'Next run': 'הרצה הבאה',
    'Schedule': 'תזמון',
    'Edit cron entries on the device (crontab -e).': 'ערוך את רשומות ה-cron במחשב עצמו (crontab -e).',
    'The agent is not running elevated (administrator / root); starting or stopping services may be refused.':
      'הסוכן לא רץ בהרשאות מנהל (administrator / root); הפעלה או עצירה של שירותים עלולה להידחות.',
    'Stop {0}?': 'לעצור את {0}?',
    'Restart {0}?': 'להפעיל מחדש את {0}?',
    'Disable {0}?': 'להשבית את {0}?',
    '{0} of {1}': '{0} מתוך {1}',
    '{0} of {1} · {2} running': '{0} מתוך {1} · {2} פועלים',
    '{0} of {1} · {2} disabled': '{0} מתוך {1} · {2} מושבתות',
    'PID': 'PID',
    'Memory': 'זיכרון',
    'Publisher': 'מפרסם',
    'Version': 'גרסה',
    'End process': 'סיים תהליך',
    'End': 'סיים',
    'End {0} (PID {1})?': 'לסיים את {0} (PID {1})?',
    'On {0}. Unsaved work in that program is lost.': 'במחשב {0}. עבודה שלא נשמרה בתוכנה הזו תאבד.',
    'On {0}.': 'במחשב {0}.',
    'Process ended.': 'התהליך הסתיים.',
    'Installed apps ({0})': 'אפליקציות מותקנות ({0})',
    'Processes ({0})': 'תהליכים ({0})',
    'Nothing matches the filter.': 'אין תוצאות לסינון.',
    'Nothing to show.': 'אין מה להציג.',
    'Disks': 'דיסקים',
    'Disk (fullest)': 'דיסק (המלא ביותר)',
    'Network': 'רשת',
    'OS': 'מערכת הפעלה',
    'User': 'משתמש',
    'Machine': 'מחשב',
    '{0} free of {1}': '{0} פנויים מתוך {1}',

    // ---- Deploy
    'Deploy apps': 'התקן אפליקציות',
    'Deploy apps?': 'להתקין אפליקציות?',
    'Install or upgrade winget packages on Windows agents': 'התקנה או עדכון של חבילות winget במחשבי Windows עם סוכן',
    'Search apps': 'חפש אפליקציות',
    'Search the winget catalog (e.g. firefox, 7zip, vlc)…': 'חפש בקטלוג winget (למשל firefox, 7zip, vlc)…',
    'Selected apps': 'אפליקציות נבחרות',
    'No apps selected yet.': 'עדיין לא נבחרו אפליקציות.',
    'Target endpoints': 'מחשבי יעד',
    'No Windows agent endpoints saved.': 'אין מחשבי Windows עם סוכן שמורים.',
    'Options': 'אפשרויות',
    'Silent install': 'התקנה שקטה',
    'Machine scope (all users)': 'התקנה לכל המשתמשים',
    'Upgrade when already installed': 'עדכן אם כבר מותקן',
    'Add': 'הוסף',
    'Added': 'נוסף',
    'Remove': 'הסר',
    'Deployment started.': 'ההתקנה התחילה.',
    'Deployment {0}': 'התקנה {0}',
    'Deployment {0} finished.': 'התקנה {0} הסתיימה.',
    'Deploy {0} app(s) to {1} endpoint(s)': 'התקן {0} אפליקציות ב-{1} מחשבים',
    '{0} match(es)': '{0} תוצאות',
    'Succeeded': 'הצליח',
    'Failed': 'נכשל',
    'Finished': 'הסתיים',
    'Starting…': 'מתחיל…',
    'Ready.': 'מוכן.',
    'Done.': 'בוצע.',
    'Failed.': 'נכשל.',
    'Update all apps': 'עדכן את כל האפליקציות',
    'Update all': 'עדכן הכל',
    'Update all apps on {0}?': 'לעדכן את כל האפליקציות במחשב {0}?',
    'Runs "winget upgrade --all" on the endpoint.': 'מריץ "winget upgrade --all" במחשב.',
    'Update All finished.': 'עדכון הכל הסתיים.',
    'Windows only': 'Windows בלבד',

    // ---- Dialog buttons / errors
    'OK': 'אישור',
    'Cancel': 'ביטול',
    'Yes': 'כן',
    'Create': 'צור',
    'Error': 'שגיאה',
    'Request failed (HTTP {0}).': 'הבקשה נכשלה (HTTP {0}).',
    'Failed (HTTP {0})': 'נכשל (HTTP {0})',
    'never': 'אף פעם',
    'just now': 'הרגע',
    '{0} min ago': 'לפני {0} דק׳',
    '{0} h ago': 'לפני {0} שע׳',
  };

  const STORE_KEY = 'homerms.lang';
  const norm = v => {
    v = String(v || '').toLowerCase();
    return v.startsWith('he') || v.startsWith('iw') ? 'he' : v.startsWith('en') ? 'en' : null;
  };
  let saved = null;
  try { saved = norm(localStorage.getItem(STORE_KEY)); } catch { /* storage blocked */ }
  const fromQuery = norm(new URLSearchParams(location.search).get('lang'));
  const lang = fromQuery || saved || norm(navigator.language) || 'en';
  if (fromQuery) { try { localStorage.setItem(STORE_KEY, fromQuery); } catch { /* ignore */ } }

  const root = document.documentElement;
  root.lang = lang;
  root.dir = lang === 'he' ? 'rtl' : 'ltr';

  // Patterns: entries with {n} become anchored regexes, longest first so specific texts win.
  const esc = s => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const patterns = Object.keys(HE).filter(k => /\{\d\}/.test(k))
    .sort((a, b) => b.length - a.length)
    .map(k => ({ k, re: new RegExp('^' + esc(k).replace(/\\\{(\d)\\\}/g, '(.+?)') + '$', 's') }));

  function fill(fmt, args) { return fmt.replace(/\{(\d)\}/g, (m, i) => (args[i] ?? '')); }

  /** Translates an exact English UI text (or a runtime text matching a {0} entry). */
  function tr(text) {
    if (lang !== 'he' || typeof text !== 'string' || !text) return text;
    const exact = HE[text];
    if (exact !== undefined) return exact;
    for (const p of patterns) {
      const m = p.re.exec(text);
      if (m) {
        const order = [...p.k.matchAll(/\{(\d)\}/g)].map(x => Number(x[1]));
        const args = [];
        // A captured piece that is itself a known UI text ("Restart", "Live", "just now") is translated too.
        order.forEach((n, i) => { args[n] = HE[m[i + 1]] !== undefined ? HE[m[i + 1]] : m[i + 1]; });
        return fill(HE[p.k], args);
      }
    }
    return text;
  }

  /** Translates a format string and fills {0}, {1}… */
  function T(fmt, ...args) { return fill(lang === 'he' && HE[fmt] !== undefined ? HE[fmt] : fmt, args); }

  function setLanguage(next) {
    next = norm(next) || 'en';
    try { localStorage.setItem(STORE_KEY, next); } catch { /* ignore */ }
    const url = new URL(location.href);
    url.searchParams.delete('lang');
    history.replaceState(null, '', url);
    location.reload();
  }

  window.HomeRmsI18n = Object.freeze({ lang, rtl: lang === 'he', tr, T, setLanguage, table: HE });
})();
