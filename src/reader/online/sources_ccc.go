package online

import (
	"bytes"
	"cmp"
	"crypto/aes"
	"crypto/cipher"
	"crypto/sha512"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"strings"
	"time"
)

type ccc struct{ connection }

func (c ccc) query(path string) (obj, error) {
	root, err := c.getJSON(path, map[string]string{"device": "web_desktop", "uuid": "null"}, nil)
	if err != nil {
		return nil, err
	}
	if root.num("code", -1) != 0 {
		return nil, fmt.Errorf("CCC：%s", root.str("message"))
	}
	if root.object("data") == nil {
		return nil, errFormat
	}
	return root.object("data"), nil
}

func (c ccc) search(q string, offset, limit int) ([]Comic, bool, error) {
	return sliceComics(offset, limit, func(page int) ([]Comic, bool, error) {
		data, err := c.query(fmt.Sprintf("book?page=%d&rows_per_page=24&sort_by=like_count&class=2&category=all&keyword=%s", page, escape(q)))
		if err != nil {
			return nil, false, err
		}
		return comicsFrom(data.items("data"), "id", "name", "image1"), page*24 < data.num("total", 0), nil
	})
}
func (c ccc) chapters(id string) ([]Chapter, error) {
	data, err := c.query("book/" + escape(id) + "/chapter")
	if err != nil {
		return nil, err
	}
	var list []Chapter
	for _, v := range data.items("chapters") {
		title := v.str("name")
		if v.num("is_free", 0) != 1 && v.num("is_buy", 0) != 1 && v.num("is_rent", 0) != 1 && v.num("sales_plan", 0) != 0 {
			title = "🔒 " + title
		}
		list = append(list, Chapter{v.str("id"), title, cmp.Or(v.str("vol_name"), "章节")})
	}
	return list, nil
}

// Keep the CCC wire format compatible with the original source and encrypted
// indexes. Each page needs an individual key returned by the account API.
func (c ccc) pages(_, id string) ([]Page, error) {
	data, err := c.query("book/chapter/" + escape(id))
	if err != nil {
		return nil, err
	}
	ids := data.object("chapter").items("proportion")
	if len(ids) == 0 || len(ids) > 2000 {
		return nil, errors.New("CCC 本章没有可读页面，请确认登录或购买权限")
	}
	_, token, _ := strings.Cut(c.Authorization, " ")
	digest := sha512.Sum512([]byte(cmp.Or(token, "freeforccc2020reading")))
	var pages []Page
	for i, v := range ids {
		if i > 0 {
			if err = pause(c.ctx, 120*time.Millisecond); err != nil {
				return nil, err
			}
		}
		id := v.str("id")
		item, err := c.query("book/chapter/image/" + escape(id))
		if err != nil {
			return nil, err
		}
		wrapped, err := base64.StdEncoding.DecodeString(item.str("key"))
		if err != nil {
			return nil, errFormat
		}
		plain, err := cbcContent(wrapped, digest[:32], digest[15:31])
		if err != nil {
			return nil, err
		}
		key, iv, ok := strings.Cut(string(plain), ":")
		if !ok {
			return nil, errFormat
		}
		pages = append(pages, Page{ID: id, URL: "https://storage.googleapis.com/ccc-www/fs/chapter_content/encrypt/" + escape(id) + "/2",
			Encryption: &ImageEncryption{key, iv}, Headers: map[string]string{"Referer": c.Website, "User-Agent": userAgent}})
	}
	return pages, nil
}

var errContent = errors.New("图片解码失败，请刷新章节或检查原站账号权限")

func cbcContent(data, key, iv []byte) ([]byte, error) {
	block, err := aes.NewCipher(key)
	if err != nil || len(data) == 0 || len(data)%aes.BlockSize != 0 || len(iv) != aes.BlockSize {
		return nil, errContent
	}
	cipher.NewCBCDecrypter(block, iv).CryptBlocks(data, data)
	n := int(data[len(data)-1])
	if n == 0 || n > aes.BlockSize || !bytes.Equal(data[len(data)-n:], bytes.Repeat([]byte{byte(n)}, n)) {
		return nil, errContent
	}
	return data[:len(data)-n], nil
}

func decodeCCC(data []byte, enc *ImageEncryption) ([]byte, error) {
	key, err := hex.DecodeString(enc.KeyHex)
	if err != nil {
		return nil, errContent
	}
	iv, err := hex.DecodeString(enc.IVHex)
	if err != nil {
		return nil, errContent
	}
	plain, err := cbcContent(data, key, iv)
	if err != nil {
		return nil, err
	}
	prefix, body, ok := bytes.Cut(plain, []byte(","))
	if !ok || !bytes.HasPrefix(prefix, []byte("data:image/")) || !bytes.HasSuffix(prefix, []byte(";base64")) {
		return nil, errContent
	}
	decoded, err := base64.StdEncoding.DecodeString(string(body))
	if err != nil || len(decoded) == 0 || len(decoded) > maxImage {
		return nil, errContent
	}
	return decoded, nil
}
