; SPDX-License-Identifier: MIT
; Copyright (c) 2026 Jochen Baier

; ThreadInsight's hook stubs for /Gh /GH (x64), for the runtime in this folder (lv_runtime.cpp).
; MSVC calls _penter after the function's prolog and _pexit before its last pops, so both
; stubs pass the function's stack pointer at the hook call ("hook sp") to the C++ handler.
; The return address of _penter identifies the function. _penter also passes the function's
; rbp, which the unwinder needs for functions with a frame pointer.
;
; Asleep (lv_awake 0: no viewer wants the program): a stub only returns, about 3 ns a call.
; Awake: a fast path first, for what nearly every call is: a pair the thread has seen at its first place in
; the index, a return to the frame on top, no event to write. It counts and times as lv_on_enter / lv_on_exit do and
; saves only the registers it uses: no XMM registers, no call into C++ (the full stub's saving and the C++ code were
; about two thirds of a call's cost). Anything else (no state yet, a wake-up, frames an exception left behind, a new
; pair, a call within the recording depth, a recorded call's exit, ...) goes to the full stub, which has unwind info,
; so a thread woken up can walk its own stack from the handler through the stub into the program's functions
; (lv_runtime.cpp, rebuild). The fast paths change nothing before they know they can do all of it.

EXTERN lv_on_enter:PROC ; void lv_on_enter(const void* fn, void* hook_sp, const FrameRegs* regs, uint64_t rcx)
EXTERN lv_on_exit:PROC  ; void lv_on_exit(void* hook_sp)
EXTERN lv_awake:BYTE    ; set while a viewer wants the program (lv_runtime.cpp)
EXTERN lv_state_slot:DWORD ; the TEB slot (TlsAlloc) with the thread's state, 64: none (lv_runtime.cpp)
EXTERN lv_wake_gen:DWORD   ; the wake-ups: a thread state of another one rebuilds its shadow stack
EXTERN lv_header:QWORD     ; the block (null: none)
EXTERN lv_mute_table:QWORD ; the muted functions (OsHeader's table, null: none; lv_os.cpp)
EXTERN lv_vector_level:BYTE ; the vector registers there are: 0 XMM, 1 YMM (AVX), 2 ZMM (AVX-512) (lv_runtime.cpp)

; Places in lv_runtime.cpp's structs (its static_asserts check them).
TS_DEPTH        EQU 0   ; ThreadState
TS_OVERFLOW     EQU 4
TS_WAKE_GEN     EQU 20
TS_SLOT         EQU 24
TS_ENTRY_OFFSET EQU 32
TS_INDEX        EQU 40
TS_INDEX_BITS   EQU 48
TS_STACK_FRAMES EQU 52  ; frames committed
TS_STACK        EQU 240
FR_SIZE         EQU 56  ; Frame
FR_ENTRY_SP     EQU 0
FR_FN           EQU 8
FR_EDGE         EQU 16
FR_START        EQU 24
FR_OBJECT       EQU 32
FR_RET          EQU 40
FR_RECORDED     EQU 48
FR_DEEP         EQU 49
ED_SIZE         EQU 40  ; lv::Edge
ED_CALLEE       EQU 0
ED_CALLER       EQU 8
ED_COUNT        EQU 16
ED_TICKS        EQU 24
ED_LAST_OBJECT  EQU 32
SLOT_TABLE      EQU 64  ; lv::ThreadSlot::table
HDR_RECORD      EQU 40  ; lv::Header::record_events
NO_FAST_SLOT    EQU 64
MUTE_BITS       EQU 15  ; lv::kMuteTableBits
MUTE_PROBES     EQU 16  ; as lv::os_muted
TEB_TLS_SLOTS   EQU 1480h
TEB_STACK_BASE  EQU 8
TEB_STACK_LIMIT EQU 10h

; The whole file in a segment aligned to 64 bytes, the asleep stubs at its start, each at the start of a 32-byte block:
; the cmp + jne pair that every hooked call runs must not cross such a boundary (Intel's jump erratum: in _pexit it did,
; the hooks asleep were about 2 ns a call slower). One segment: a jump from a segment of their own to the fast
; paths was assembled short, without a relocation, and jumped to the ret.
_LVHOOK SEGMENT ALIGN(64) READ EXECUTE 'CODE'

PUBLIC _penter
PUBLIC _pexit

_penter PROC
	cmp		byte ptr [lv_awake], 0
	jne		lv_penter_awake
	ret
_penter ENDP

ALIGN 32
_pexit PROC
	cmp		byte ptr [lv_awake], 0
	jne		lv_pexit_awake
	ret
_pexit ENDP

; The fast paths, entered by a jump from _penter / _pexit: [rsp] is the return address into the hooked function.

; After its nine pushes: the function's id at [rsp + 72], its rcx (`this`) at [rsp + 56], the hook sp rsp + 80.
EN_FN  EQU 72
EN_OBJ EQU 56
EN_HSP EQU 80

lv_penter_awake PROC FRAME
	push	rax
	.pushreg rax
	push	rcx
	.pushreg rcx
	push	rdx
	.pushreg rdx
	push	r8
	.pushreg r8
	push	r9
	.pushreg r9
	push	r10
	.pushreg r10
	push	r11
	.pushreg r11
	push	rbx
	.pushreg rbx
	push	r12
	.pushreg r12
	.endprolog
	mov		eax, dword ptr [lv_state_slot]
	cmp		eax, NO_FAST_SLOT
	jae		enter_slow
	mov		r8, qword ptr gs:[rax*8 + TEB_TLS_SLOTS]	; the thread's state
	test	r8, r8
	jz		enter_slow
	mov		eax, dword ptr [lv_wake_gen]
	cmp		dword ptr [r8 + TS_WAKE_GEN], eax
	jne		enter_slow									; its shadow stack is made anew
	cmp		dword ptr [r8 + TS_OVERFLOW], 0
	jne		enter_slow
	lea		r9, [rsp + EN_HSP]							; hook sp
	mov		edx, dword ptr [r8 + TS_DEPTH]				; depth
	xor		r10d, r10d									; caller: none
	test	edx, edx
	jz		enter_lookup
	cmp		edx, dword ptr [r8 + TS_STACK_FRAMES]
	jae		enter_slow									; no room committed (or kMaxDepth): grow_stack, overflow
	imul	rax, rdx, FR_SIZE
	lea		r11, [r8 + rax + TS_STACK - FR_SIZE]		; the caller's frame
	cmp		qword ptr [r11 + FR_ENTRY_SP], r9
	jbe		enter_slow									; a frame an exception left behind
	mov		r10, qword ptr [r11 + FR_FN]
	; Its call is over if its return address was written over (lv_on_enter: left_behind). Read only on the stack the thread
	; is on, as the TEB tells it.
	mov		rax, qword ptr [r11 + FR_ENTRY_SP]
	cmp		rax, qword ptr gs:[TEB_STACK_BASE]
	jae		enter_lookup
	cmp		r9, qword ptr gs:[TEB_STACK_LIMIT]
	jb		enter_lookup
	mov		rax, qword ptr [rax]
	cmp		rax, qword ptr [r11 + FR_RET]
	jne		enter_slow
enter_lookup:
	mov		rax, 9E3779B97F4A7C15h						; pair_hash(caller, fn)
	imul	rax, r10
	xor		rax, qword ptr [rsp + EN_FN]
	mov		r11, 0C2B2AE3D27D4EB4Fh
	imul	rax, r11
	mov		ecx, 64
	sub		ecx, dword ptr [r8 + TS_INDEX_BITS]
	shr		rax, cl
	mov		r11, qword ptr [r8 + TS_INDEX]
	mov		eax, dword ptr [r11 + rax*4]				; the pair's number + 1 at its first place
	test	eax, eax
	jz		enter_slow
	dec		eax
	imul	rcx, rax, ED_SIZE
	mov		r11, qword ptr [r8 + TS_SLOT]
	lea		r11, [r11 + rcx + SLOT_TABLE]				; its edge
	mov		rcx, qword ptr [rsp + EN_FN]
	cmp		qword ptr [r11 + ED_CALLEE], rcx
	jne		enter_slow
	cmp		qword ptr [r11 + ED_CALLER], r10
	jne		enter_slow
	mov		rcx, qword ptr [r8 + TS_ENTRY_OFFSET]
	mov		rcx, qword ptr [rcx + rax*8]
	cmp		rcx, -1
	je		enter_slow									; its entry offset not known yet
	add		rcx, r9										; entry sp
	test	edx, edx
	jz		enter_depth
	imul	rax, rdx, FR_SIZE
	cmp		qword ptr [r8 + rax + TS_STACK - FR_SIZE + FR_ENTRY_SP], rcx
	jbe		enter_slow									; a frame an exception left between hook sp and entry sp
enter_depth:
	; Its start first, then whether it is recorded (as lv_on_enter: a viewer that switches recording on meanwhile finds
	; the call started before, and the mute table's lookup is in its time).
	mov		r9d, edx									; depth
	rdtsc
	shl		rdx, 32
	or		rdx, rax									; start
	xor		r10d, r10d									; deep
	mov		rax, qword ptr [lv_header]
	test	rax, rax
	jz		enter_push
	mov		eax, dword ptr [rax + HDR_RECORD]
	test	eax, eax
	jz		enter_push									; not recording
	cmp		r9d, eax
	jb		enter_within
	mov		r10d, 1
enter_push:
	; r8 the state, r9d its depth, r11 the edge, rcx the entry sp, rdx the start, r10b deep
	inc		qword ptr [r11 + ED_COUNT]
	mov		rax, qword ptr [rsp + EN_OBJ]
	mov		qword ptr [r11 + ED_LAST_OBJECT], rax
	imul	rbx, r9, FR_SIZE
	lea		rbx, [r8 + rbx + TS_STACK]					; its frame
	inc		r9d
	mov		dword ptr [r8 + TS_DEPTH], r9d
	mov		qword ptr [rbx + FR_ENTRY_SP], rcx
	mov		rcx, qword ptr [rcx]						; its return address
	mov		qword ptr [rbx + FR_RET], rcx
	mov		rcx, qword ptr [rsp + EN_FN]
	mov		qword ptr [rbx + FR_FN], rcx
	mov		qword ptr [rbx + FR_EDGE], r11
	mov		qword ptr [rbx + FR_START], rdx
	mov		qword ptr [rbx + FR_OBJECT], rax
	mov		byte ptr [rbx + FR_RECORDED], 0
	mov		byte ptr [rbx + FR_DEEP], r10b
	pop		r12
	pop		rbx
	pop		r11
	pop		r10
	pop		r9
	pop		r8
	pop		rdx
	pop		rcx
	pop		rax
	ret
enter_within:
	; Within the recording depth: recorded (its event, the runtime's own muting: lv_on_enter) unless the function is muted
	; (lv::os_muted). Muted: counted and timed here, as a call beyond the depth but not deep (as lv_on_enter does).
	mov		rax, qword ptr [lv_mute_table]
	test	rax, rax
	jz		enter_slow
	mov		rbx, qword ptr [rsp + EN_FN]
	mov		r10, 9E3779B97F4A7C15h
	imul	r10, rbx
	shr		r10, 64 - MUTE_BITS
	mov		r12d, MUTE_PROBES
enter_mute_probe:
	cmp		qword ptr [rax + r10*8], rbx
	je		enter_muted
	cmp		qword ptr [rax + r10*8], 0
	je		enter_slow									; not muted
	inc		r10d
	and		r10d, (1 SHL MUTE_BITS) - 1
	dec		r12d
	jnz		enter_mute_probe
	jmp		enter_slow
enter_muted:
	xor		r10d, r10d									; not deep
	jmp		enter_push
enter_slow:
	pop		r12
	pop		rbx
	pop		r11
	pop		r10
	pop		r9
	pop		r8
	pop		rdx
	pop		rcx
	pop		rax
	jmp		lv_penter_full
lv_penter_awake ENDP

; After its five pushes: the hook sp rsp + 48.
EX_HSP EQU 48

lv_pexit_awake PROC FRAME
	push	rax
	.pushreg rax
	push	rcx
	.pushreg rcx
	push	rdx
	.pushreg rdx
	push	r8
	.pushreg r8
	push	r9
	.pushreg r9
	.endprolog
	rdtsc
	shl		rdx, 32
	or		rax, rdx									; now
	mov		ecx, dword ptr [lv_state_slot]
	cmp		ecx, NO_FAST_SLOT
	jae		exit_slow
	mov		rcx, qword ptr gs:[rcx*8 + TEB_TLS_SLOTS]	; the thread's state
	test	rcx, rcx
	jz		exit_slow
	mov		edx, dword ptr [lv_wake_gen]
	cmp		dword ptr [rcx + TS_WAKE_GEN], edx
	jne		exit_slow
	cmp		dword ptr [rcx + TS_OVERFLOW], 0
	jne		exit_slow
	mov		edx, dword ptr [rcx + TS_DEPTH]
	test	edx, edx
	jz		exit_slow
	dec		edx
	imul	r8, rdx, FR_SIZE
	lea		r8, [rcx + r8 + TS_STACK]					; the frame on top: its own
	lea		r9, [rsp + EX_HSP]
	cmp		qword ptr [r8 + FR_ENTRY_SP], r9
	jb		exit_slow									; frames an exception left behind
	cmp		byte ptr [r8 + FR_RECORDED], 0
	jne		exit_recorded
exit_pop:
	mov		dword ptr [rcx + TS_DEPTH], edx
	sub		rax, qword ptr [r8 + FR_START]
	mov		r9, qword ptr [r8 + FR_EDGE]
	add		qword ptr [r9 + ED_TICKS], rax
	pop		r9
	pop		r8
	pop		rdx
	pop		rcx
	pop		rax
	ret
exit_recorded:
	mov		r9, qword ptr [lv_header]
	test	r9, r9
	jz		exit_pop
	cmp		dword ptr [r9 + HDR_RECORD], 0
	je		exit_pop									; recording off since: no exit event
exit_slow:
	pop		r9
	pop		r8
	pop		rdx
	pop		rcx
	pop		rax
	jmp		lv_pexit_full
lv_pexit_awake ENDP

; The full stubs, entered by a jump from the fast paths: [rsp] is the return address into the hooked function.
; After the prolog: [rbp] = function's rbp, [rbp + 48] = function's rcx (`this` for member
; functions), [rbp + 64] = return address of the hook call, rbp + 72 = hook sp.
; On the stack from rsp: 32 bytes for the callee, the callee-saved registers (lv_penter_full), which vector registers were
; saved (0, 1, 2 as lv_vector_level), those.
SV_REGS   EQU 32
SV_LEVEL  EQU 96
SV_VEC    EQU 128
SV_SIZE   EQU SV_VEC + 6 * 64

; The vector registers with arguments (__vectorcall: xmm0-5, also ymm and zmm) or a return value, whole: only their low
; 128 bits were saved, and the runtime's C++ (a memset in the C runtime, with AVX) cleared the rest: a function with
; __m256 arguments got half of them as 0. vzeroupper after saving: the SSE code that follows is slow while
; upper halves are in use.
SAVE_VECTORS MACRO
	LOCAL ymms, xmms, saved
	movzx	eax, byte ptr [lv_vector_level]
	test	eax, eax
	jz		xmms
	cmp		eax, 2
	jne		ymms
	mov		ecx, 1
	xgetbv											; which registers are in use (XINUSE)
	test	eax, 40h								; the upper halves of zmm0-15
	mov		eax, 1
	jz		ymms
	vmovups	zmmword ptr [rsp + SV_VEC], zmm0
	vmovups	zmmword ptr [rsp + SV_VEC + 64], zmm1
	vmovups	zmmword ptr [rsp + SV_VEC + 128], zmm2
	vmovups	zmmword ptr [rsp + SV_VEC + 192], zmm3
	vmovups	zmmword ptr [rsp + SV_VEC + 256], zmm4
	vmovups	zmmword ptr [rsp + SV_VEC + 320], zmm5
	vzeroupper
	mov		eax, 2
	jmp		saved
ymms:
	vmovups	ymmword ptr [rsp + SV_VEC], ymm0
	vmovups	ymmword ptr [rsp + SV_VEC + 64], ymm1
	vmovups	ymmword ptr [rsp + SV_VEC + 128], ymm2
	vmovups	ymmword ptr [rsp + SV_VEC + 192], ymm3
	vmovups	ymmword ptr [rsp + SV_VEC + 256], ymm4
	vmovups	ymmword ptr [rsp + SV_VEC + 320], ymm5
	vzeroupper
	jmp		saved
xmms:
	movaps	[rsp + SV_VEC], xmm0
	movaps	[rsp + SV_VEC + 64], xmm1
	movaps	[rsp + SV_VEC + 128], xmm2
	movaps	[rsp + SV_VEC + 192], xmm3
	movaps	[rsp + SV_VEC + 256], xmm4
	movaps	[rsp + SV_VEC + 320], xmm5
saved:
	mov		dword ptr [rsp + SV_LEVEL], eax
ENDM

; YMM registers whose upper halves were all 0 (a program without AVX code) are loaded as XMM ones, which clears the upper
; halves: loaded whole they count as in use from then on, and each SSE instruction of the program was slower.
RESTORE_VECTORS MACRO
	LOCAL xmms, zmms, clean, restored
	mov		eax, dword ptr [rsp + SV_LEVEL]
	test	eax, eax
	jz		xmms
	cmp		eax, 2
	je		zmms
	vmovups	xmm0, xmmword ptr [rsp + SV_VEC + 16]
	vorps	xmm0, xmm0, xmmword ptr [rsp + SV_VEC + 64 + 16]
	vorps	xmm0, xmm0, xmmword ptr [rsp + SV_VEC + 128 + 16]
	vorps	xmm0, xmm0, xmmword ptr [rsp + SV_VEC + 192 + 16]
	vorps	xmm0, xmm0, xmmword ptr [rsp + SV_VEC + 256 + 16]
	vorps	xmm0, xmm0, xmmword ptr [rsp + SV_VEC + 320 + 16]
	vptest	xmm0, xmm0
	jz		clean
	vmovups	ymm0, ymmword ptr [rsp + SV_VEC]
	vmovups	ymm1, ymmword ptr [rsp + SV_VEC + 64]
	vmovups	ymm2, ymmword ptr [rsp + SV_VEC + 128]
	vmovups	ymm3, ymmword ptr [rsp + SV_VEC + 192]
	vmovups	ymm4, ymmword ptr [rsp + SV_VEC + 256]
	vmovups	ymm5, ymmword ptr [rsp + SV_VEC + 320]
	jmp		restored
clean:
	vmovaps	xmm0, xmmword ptr [rsp + SV_VEC]
	vmovaps	xmm1, xmmword ptr [rsp + SV_VEC + 64]
	vmovaps	xmm2, xmmword ptr [rsp + SV_VEC + 128]
	vmovaps	xmm3, xmmword ptr [rsp + SV_VEC + 192]
	vmovaps	xmm4, xmmword ptr [rsp + SV_VEC + 256]
	vmovaps	xmm5, xmmword ptr [rsp + SV_VEC + 320]
	jmp		restored
zmms:
	vmovups	zmm0, zmmword ptr [rsp + SV_VEC]
	vmovups	zmm1, zmmword ptr [rsp + SV_VEC + 64]
	vmovups	zmm2, zmmword ptr [rsp + SV_VEC + 128]
	vmovups	zmm3, zmmword ptr [rsp + SV_VEC + 192]
	vmovups	zmm4, zmmword ptr [rsp + SV_VEC + 256]
	vmovups	zmm5, zmmword ptr [rsp + SV_VEC + 320]
	jmp		restored
xmms:
	movaps	xmm0, [rsp + SV_VEC]
	movaps	xmm1, [rsp + SV_VEC + 64]
	movaps	xmm2, [rsp + SV_VEC + 128]
	movaps	xmm3, [rsp + SV_VEC + 192]
	movaps	xmm4, [rsp + SV_VEC + 256]
	movaps	xmm5, [rsp + SV_VEC + 320]
restored:
ENDM

SAVE_VOLATILE MACRO
	push	rax
	.pushreg rax
	push	rcx
	.pushreg rcx
	push	rdx
	.pushreg rdx
	push	r8
	.pushreg r8
	push	r9
	.pushreg r9
	push	r10
	.pushreg r10
	push	r11
	.pushreg r11
	push	rbp
	.pushreg rbp
	mov		rbp, rsp
	.setframe rbp, 0
	.endprolog
	and		rsp, -64
	sub		rsp, SV_SIZE
	SAVE_VECTORS
ENDM

RESTORE_VOLATILE MACRO
	RESTORE_VECTORS
	mov		rsp, rbp
	pop		rbp
	pop		r11
	pop		r10
	pop		r9
	pop		r8
	pop		rdx
	pop		rcx
	pop		rax
ENDM

lv_penter_full PROC FRAME
	SAVE_VOLATILE
	; The function's callee-saved registers (a struct of eight, in this order: rbx, rbp, rsi, rdi, r12, r13, r14, r15),
	; for the unwinder: a function's frame register is any of them (MSVC takes r13 in AddressSanitizer code, with
	; rbp as the sanitizer's frame base), and it needs the one the unwind info names (a crash in RtlVirtualUnwind).
	mov		[rsp + SV_REGS], rbx
	mov		rax, [rbp]
	mov		[rsp + SV_REGS + 8], rax
	mov		[rsp + SV_REGS + 16], rsi
	mov		[rsp + SV_REGS + 24], rdi
	mov		[rsp + SV_REGS + 32], r12
	mov		[rsp + SV_REGS + 40], r13
	mov		[rsp + SV_REGS + 48], r14
	mov		[rsp + SV_REGS + 56], r15
	mov		rcx, [rbp + 64]
	lea		rdx, [rbp + 72]
	lea		r8, [rsp + SV_REGS]
	mov		r9, [rbp + 48]
	call	lv_on_enter
	RESTORE_VOLATILE
	ret
lv_penter_full ENDP

lv_pexit_full PROC FRAME
	SAVE_VOLATILE
	lea		rcx, [rbp + 72]
	call	lv_on_exit
	RESTORE_VOLATILE
	ret
lv_pexit_full ENDP

_LVHOOK ENDS

END
