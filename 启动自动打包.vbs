Option Explicit
Dim shell, fso, base, exe
Set shell = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
base = fso.GetParentFolderName(WScript.ScriptFullName)
exe = fso.BuildPath(base, "app\AutoPack.exe")
If fso.FileExists(exe) Then
    shell.CurrentDirectory = base
    shell.Run Chr(34) & exe & Chr(34), 1, False
Else
    MsgBox "Executable missing: app\AutoPack.exe", 48, "AutoPack"
End If
