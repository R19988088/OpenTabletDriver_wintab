' ============================================================
'  OTD watchdog pulse (Task Scheduler, every 5 minutes)
'  Runs under wscript so no console window ever appears.
'  Rules:
'    watchdog running   -> nothing
'    OTD running        -> nothing (watchdog cannot adopt it)
'    both gone          -> start watchdog hidden, it starts OTD
'    watchdog exe gone  -> exit silently (never raise a WSH dialog)
'  The exe is looked up next to this script, so the pair must be
'  copied together into the app folder (D:\app\OpenTabletDriver).
' ============================================================
Option Explicit

Dim fso, shell, here, exePath, logPath
Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")

here = fso.GetParentFolderName(WScript.ScriptFullName)
exePath = fso.BuildPath(here, "OtdWatchdog.exe")

If ProcRunning("OtdWatchdog.exe") Then WScript.Quit 0
If ProcRunning("OpenTabletDriver.Slim.exe") Then WScript.Quit 0
If Not fso.FileExists(exePath) Then WScript.Quit 0

On Error Resume Next
shell.Run Chr(34) & exePath & Chr(34), 0, False
If Err.Number <> 0 Then
    Log "start failed " & Err.Number & " " & Err.Description
End If
On Error GoTo 0

WScript.Quit 0

Function ProcRunning(procName)
    Dim query
    ProcRunning = False
    On Error Resume Next
    Set query = GetObject("winmgmts:\\.\root\cimv2").ExecQuery _
        ("SELECT ProcessId FROM Win32_Process WHERE Name='" & procName & "'")
    If Err.Number = 0 Then ProcRunning = (query.Count > 0)
    On Error GoTo 0
End Function

Sub Log(text)
    On Error Resume Next
    logPath = shell.ExpandEnvironmentStrings("%LOCALAPPDATA%") & "\OTDWintab\pulse.log"
    Dim file
    Set file = fso.OpenTextFile(logPath, 8, True)
    file.WriteLine Now & " " & text
    file.Close
    On Error GoTo 0
End Sub
