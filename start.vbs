' يشغّل المترجم بدون نافذة سوداء
' يظهر في Task Manager باسم «مترجم الشاشة الفوري» (runtime\ArabicScreenTranslator.exe)
Set sh = CreateObject("WScript.Shell")
Set fs = CreateObject("Scripting.FileSystemObject")
dir = fs.GetParentFolderName(WScript.ScriptFullName)
exe = dir & "\runtime\ArabicScreenTranslator.exe"
If Not fs.FileExists(exe) Then exe = "pythonw"
sh.CurrentDirectory = dir
sh.Run """" & exe & """ """ & dir & "\translator.py""", 0, False
