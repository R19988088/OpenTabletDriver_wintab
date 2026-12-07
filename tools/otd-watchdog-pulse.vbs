' ============================================================
'  OTD 看护脉冲（计划任务每 5 分钟跑一次）
'  用 wscript 跑，全程不创建控制台窗口 —— 之前用 cmd /c 每次都会闪一下黑窗
'  看护还在就什么都不做；不在了就用隐藏窗口把它拉起来
' ============================================================
Option Explicit

Dim wmi, procs, shell, logPath, fso, logFile
Set wmi = GetObject("winmgmts:\\.\root\cimv2")
Set procs = wmi.ExecQuery("SELECT ProcessId FROM Win32_Process WHERE Name='OtdWatchdog.exe'")

If procs.Count = 0 Then
    Set shell = CreateObject("WScript.Shell")
    ' 0 = 隐藏窗口；False = 不等待
    On Error Resume Next
    shell.Run """D:\app\OpenTabletDriver\OtdWatchdog.exe""", 0, False
    If Err.Number <> 0 Then
        logPath = shell.ExpandEnvironmentStrings("%LOCALAPPDATA%") & "\OTD-startup-cleanup.log"
        Set fso = CreateObject("Scripting.FileSystemObject")
        Set logFile = fso.OpenTextFile(logPath, 8, True)
        logFile.WriteLine Now & " watchdog pulse: start failed " & Err.Description
        logFile.Close
    End If
    On Error GoTo 0
End If
