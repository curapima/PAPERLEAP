package reader

import (
	"errors"
	"fmt"
	"path/filepath"
	"runtime"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Slot numbers in the versioned OrtApi C ABI from onnxruntime_c_api.h,
// Microsoft.ML.OnnxRuntime.DirectML 1.24.4. Request the matching API before
// reading its prefix. The DML provider factory is a separately exported symbol.
const (
	ortVersion           = 24
	ortErrorMessage      = 2
	ortCreateEnv         = 3
	ortCreateSession     = 8 // CreateSessionFromArray
	ortRun               = 9
	ortCreateOptions     = 10
	ortExecutionMode     = 13
	ortDisableMemPattern = 17
	ortCreateTensor      = 49 // CreateTensorWithDataAsOrtValue
	ortCreateCPUMemory   = 69
	ortReleaseEnv        = 92
	ortReleaseStatus     = 93
	ortReleaseMemory     = 94
	ortReleaseSession    = 95
	ortReleaseValue      = 96
	ortReleaseOptions    = 100
	ortAddSessionConfig  = 130
)

type dmlRunner struct {
	lib, dml     windows.Handle
	api          [ortAddSessionConfig + 1]uintptr
	env, session uintptr
}

// Copy a native pointer table while its library is loaded. Never cast a
// syscall result back to a Go pointer or retain the DLL's table after Close.
func readORT(addr uintptr, dst []uintptr) error {
	if addr == 0 {
		return errors.New("invalid ONNX Runtime API pointer")
	}
	return windows.ReadProcessMemory(windows.CurrentProcess(), addr,
		(*byte)(unsafe.Pointer(&dst[0])), uintptr(len(dst))*unsafe.Sizeof(dst[0]), nil)
}

func newTileRunner(path string, model []byte) (tileRunner, error) {
	if !filepath.IsAbs(path) || len(model) == 0 {
		return nil, errors.New("missing DirectML runtime or model")
	}
	r := &dmlRunner{}
	if err := r.open(path, model); err != nil {
		return nil, errors.Join(err, r.Close())
	}
	return r, nil
}

func (r *dmlRunner) open(path string, model []byte) error {
	// DirectML can be delay-loaded. Keep the copy from the NuGet package
	// resident so the delay loader doesn't search the current working folder.
	const search = windows.LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | windows.LOAD_LIBRARY_SEARCH_SYSTEM32
	var err error
	r.dml, err = windows.LoadLibraryEx(filepath.Join(filepath.Dir(path), "DirectML.dll"), 0, search)
	if err != nil {
		return fmt.Errorf("loading DirectML.dll: %w", err)
	}
	r.lib, err = windows.LoadLibraryEx(path, 0, search)
	if err != nil {
		return fmt.Errorf("loading ONNX Runtime: %w", err)
	}
	baseProc, err := windows.GetProcAddress(r.lib, "OrtGetApiBase")
	if err != nil {
		return err
	}
	provider, err := windows.GetProcAddress(r.lib, "OrtSessionOptionsAppendExecutionProvider_DML")
	if err != nil {
		return err
	}
	base, _, _ := syscall.SyscallN(baseProc)
	var getAPI [1]uintptr
	if err := readORT(base, getAPI[:]); err != nil {
		return err
	}
	table, _, _ := syscall.SyscallN(getAPI[0], ortVersion)
	if table == 0 {
		return fmt.Errorf("ONNX Runtime lacks API version %d", ortVersion)
	}
	if err := readORT(table, r.api[:]); err != nil {
		return err
	}
	id := []byte("PAPERLEAP\x00")
	if err := r.call(ortCreateEnv, 3, uintptr(unsafe.Pointer(&id[0])), uintptr(unsafe.Pointer(&r.env))); err != nil {
		return err
	}
	var opt uintptr
	if err := r.call(ortCreateOptions, uintptr(unsafe.Pointer(&opt))); err != nil {
		return err
	}
	defer syscall.SyscallN(r.api[ortReleaseOptions], opt)
	// DirectML requires sequential execution and the memory pattern off.
	if err := r.call(ortExecutionMode, opt, 0); err != nil {
		return err
	}
	if err := r.call(ortDisableMemPattern, opt); err != nil {
		return err
	}
	status, _, _ := syscall.SyscallN(provider, opt, 0)
	if err := r.check(status); err != nil {
		return err
	}
	key, value := []byte("session.disable_cpu_ep_fallback\x00"), []byte("1\x00")
	if err := r.call(ortAddSessionConfig, opt, uintptr(unsafe.Pointer(&key[0])), uintptr(unsafe.Pointer(&value[0]))); err != nil {
		return err
	}
	return r.call(ortCreateSession, r.env, uintptr(unsafe.Pointer(&model[0])), uintptr(len(model)),
		opt, uintptr(unsafe.Pointer(&r.session)))
}

//go:uintptrescapes
func (r *dmlRunner) call(slot int, args ...uintptr) error {
	status, _, _ := syscall.SyscallN(r.api[slot], args...)
	return r.check(status)
}

func (r *dmlRunner) check(status uintptr) error {
	if status == 0 {
		return nil
	}
	defer syscall.SyscallN(r.api[ortReleaseStatus], status)
	ptr, _, _ := syscall.SyscallN(r.api[ortErrorMessage], status)
	var msg [1024]byte
	if ptr != 0 && windows.ReadProcessMemory(windows.CurrentProcess(), ptr, &msg[0], uintptr(len(msg)), nil) == nil {
		return fmt.Errorf("DirectML: %s", windows.ByteSliceToString(msg[:]))
	}
	return errors.New("DirectML inference failed")
}

func (r *dmlRunner) tensor(memory uintptr, data []byte, side int, value *uintptr) error {
	dims := [4]int64{1, 1, int64(side), int64(side)}
	const uint8Tensor = 2
	return r.call(ortCreateTensor, memory, uintptr(unsafe.Pointer(&data[0])), uintptr(len(data)),
		uintptr(unsafe.Pointer(&dims[0])), 4, uint8Tensor, uintptr(unsafe.Pointer(value)))
}

func (r *dmlRunner) run(input, output []byte) error {
	var memory, source, target uintptr
	if err := r.call(ortCreateCPUMemory, 1, 0, uintptr(unsafe.Pointer(&memory))); err != nil {
		return err
	}
	defer syscall.SyscallN(r.api[ortReleaseMemory], memory)
	// OrtValues point into Go buffers over several calls. Release the
	// native handles before unpinning, including on every error path.
	var pins runtime.Pinner
	pins.Pin(&input[0])
	pins.Pin(&output[0])
	defer pins.Unpin()
	if err := r.tensor(memory, input, aiInput, &source); err != nil {
		return err
	}
	defer syscall.SyscallN(r.api[ortReleaseValue], source)
	if err := r.tensor(memory, output, aiOutput, &target); err != nil {
		return err
	}
	defer syscall.SyscallN(r.api[ortReleaseValue], target)
	inputName, outputName := []byte("pixels\x00"), []byte("enhanced\x00")
	in, out := &inputName[0], &outputName[0]
	return r.call(ortRun, r.session, 0, uintptr(unsafe.Pointer(&in)), uintptr(unsafe.Pointer(&source)), 1,
		uintptr(unsafe.Pointer(&out)), 1, uintptr(unsafe.Pointer(&target)))
}

func (r *dmlRunner) Close() error {
	if r.session != 0 {
		syscall.SyscallN(r.api[ortReleaseSession], r.session)
	}
	if r.env != 0 {
		syscall.SyscallN(r.api[ortReleaseEnv], r.env)
	}
	var err error
	if r.lib != 0 {
		err = windows.FreeLibrary(r.lib)
	}
	if r.dml != 0 {
		err = errors.Join(err, windows.FreeLibrary(r.dml))
	}
	*r = dmlRunner{}
	return err
}
