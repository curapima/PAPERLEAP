package update

import (
	"bytes"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"

	"golang.org/x/sys/windows"
)

const backupEnv = "PAPERLEAP_UPDATE_BACKUP"

func backupName(exe, token string) string {
	return exe + "." + token + ".old"
}

// Take the token before starting any plugins. The new process removes only
// this install's backup after acquiring the single instance lock and starting.
func CleanupOnReady(exe string) func() {
	token := os.Getenv(backupEnv)
	os.Unsetenv(backupEnv)
	return func() {
		if data, err := hex.DecodeString(token); exe != "" && err == nil && len(data) == 16 {
			os.Remove(backupName(exe, token))
		}
	}
}

// MoveFile, unlike os.Rename on Windows, will never overwrite another file.
func move(from, to string) error {
	a, err := windows.UTF16PtrFromString(from)
	if err != nil {
		return err
	}
	b, err := windows.UTF16PtrFromString(to)
	if err != nil {
		return err
	}
	return windows.MoveFile(a, b)
}

// Install runs after the app event loop has stopped and both stores have flushed.
// Windows lets us rename the running image. MyGo waits for its lock on restart.
func (r *Release) Install(exe, staged string) error {
	info, err := os.Lstat(staged)
	if err != nil || !info.Mode().IsRegular() || info.Size() != r.Size {
		return errIntegrity
	}
	// Recheck the bytes after the user chose to restart. Deny writes while
	// hashing and launching, but allow the rename on the same volume.
	name, err := windows.UTF16PtrFromString(staged)
	if err != nil {
		return err
	}
	h, err := windows.CreateFile(name, windows.GENERIC_READ, windows.FILE_SHARE_READ|windows.FILE_SHARE_DELETE,
		nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return err
	}
	f := os.NewFile(uintptr(h), staged)
	defer f.Close()
	hash := sha256.New()
	if n, err := io.Copy(hash, io.LimitReader(f, r.Size+1)); err != nil || n != r.Size || !bytes.Equal(hash.Sum(nil), r.digest) {
		return errIntegrity
	}
	var id [16]byte
	rand.Read(id[:])
	token := hex.EncodeToString(id[:])
	old := backupName(exe, token)
	if err := move(exe, old); err != nil {
		return fmt.Errorf("无法替换程序，请检查目录权限或文件占用。%w", err)
	}
	if err = move(staged, exe); err == nil {
		if err = launch(exe, token, f); err == nil {
			return nil
		}
		// Move the failed image back to staging for the caller to discard.
		if rollback := move(exe, staged); rollback != nil {
			return fmt.Errorf("新版无法启动，旧版保存在 %s。%w", old, errors.Join(err, rollback))
		}
	}
	if rollback := move(old, exe); rollback != nil {
		return fmt.Errorf("更新失败，旧版保存在 %s。%w", old, errors.Join(err, rollback))
	}
	return fmt.Errorf("更新失败，已恢复旧版，请重新打开 PAPERLEAP。%w", err)
}

// Pin the destination until CreateProcess returns. A different file placed
// at the temporary path during the rename must never be launched.
func launch(exe, token string, verified *os.File) error {
	name, err := windows.UTF16PtrFromString(exe)
	if err != nil {
		return err
	}
	h, err := windows.CreateFile(name, windows.GENERIC_READ, windows.FILE_SHARE_READ,
		nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return err
	}
	pinned := os.NewFile(uintptr(h), exe)
	defer pinned.Close()
	a, err := verified.Stat()
	if err != nil {
		return err
	}
	b, err := pinned.Stat()
	if err != nil || !os.SameFile(a, b) {
		return errIntegrity
	}
	cmd := exec.Command(exe)
	cmd.Env = append(os.Environ(), backupEnv+"="+token)
	if err := cmd.Start(); err != nil {
		return err
	}
	cmd.Process.Release()
	return nil
}
