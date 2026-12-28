; SPDX-License-Identifier: MIT
; Copyright (c) 2026 Jochen Baier

; _penter and _pexit that do nothing, for ThreadInsightNoHooks.lib: it goes into every static library built with hooks
; (ThreadInsight.targets). A program that links such a library and has no ThreadInsight itself (a tool, a unit test, another
; solution) links and runs as before: these are taken. A program with the runtime takes the runtime's, asked for first
; (/INCLUDE in ThreadInsight.targets). Assembled twice, one function per object: whichever is missing is taken alone.
.code
IFDEF HOOK_ENTER
_penter PROC
	ret
_penter ENDP
ELSE
_pexit PROC
	ret
_pexit ENDP
ENDIF
END
