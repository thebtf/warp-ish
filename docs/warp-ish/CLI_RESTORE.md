# Restore an OMP conversation in a Windows PowerShell pane

Enable **Settings → General → Restore windows, tabs, and panes on startup** to reopen the layout. To resume ordinary OMP launches after closing warp-ish, also enable **Restore active CLI sessions on startup**. Type `omp`, `omp.exe` or `omp --profile nvmd-selfhost` at a local PowerShell prompt. Each launch gets its own OMP terminal-session binding, including simultaneous launches in the same directory. A clean application exit captures the current transcript while the corresponding OMP executable is still the shell's unique direct OMP child. The setting defaults to off.

To opt in for a single launch independently of the setting:

~~~powershell
Start-WarpIshOmp -RestoreOnReopen
~~~

Pass `-ProfileName nvmd-selfhost` for a named OMP profile. The command opts this launch into recovery. Close warp-ish while OMP is running, then open warp-ish again. After its local PowerShell prompt is ready, the saved pane resumes the conversation recorded by that OMP process. Ending OMP yourself disarms the launch. A missing conversation, directory, executable, or changed profile leaves the prompt available. If an interrupted shutdown leaves two registrations for one pane, automatic recovery waits for the user to choose the conversation.

If the saved directory or profile is temporarily unavailable, reopen it, return to the original directory and run `Resume-WarpIshOmp` in that pane. When OMP returns a nonzero exit status with a recorded transcript, the same command retries that conversation. After either failure, the next terminal startup leaves the shell free for other work.

With automatic CLI recovery disabled, plain `omp` opens normally. To explicitly return to its recorded conversation after reopening its pane, run `Resume-WarpIshOmp` there. Use the same `-ProfileName` if you originally supplied `omp --profile`. This command requires a matching working directory and an existing transcript. A new pane has a different identity, even when it opens in the same directory.

Session data and conversation changes belong to OMP. The terminal keeps the pane identifier, active launch identifier, program path, directory and profile. An opt-in launch holds a Windows file handle until OMP exits. Closing warp-ish transfers that registration before ConPTY teardown. If the terminal process ends unexpectedly, Windows releases the handle and a following launch can recover an explicitly managed launch. An ordinary launch requires a clean quit to capture the foreground process and its transcript UUID. The existing quit confirmation and Windows console close notification still apply. An in-flight model request or an unsent draft has no independent recovery guarantee.

This implementation supports local PowerShell and OMP. The supported invocation is either a fresh OMP session or an explicit return to the transcript of the same pane. Other command lines and harnesses retain fresh-shell startup.
