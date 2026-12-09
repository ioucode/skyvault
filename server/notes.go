package main

import (
	"net/http"
	"strconv"
)

const (
	maxNoteBlob  = 96 << 10 // 单条笔记密文上限
	maxNoteCount = 1000
)

func (s *Server) listNotes(_ http.ResponseWriter, _ *http.Request, u *User, _ *Session) (any, error) {
	return s.store.ListNotes(u.ID)
}

type noteReq struct {
	Blob        string `json:"blob"`
	BaseUpdated int64  `json:"baseUpdated"`
}

func validNote(b string) error {
	if !validBlob(b, maxNoteBlob) {
		return badRequest("笔记为空或太大(上限 96KB)")
	}
	return nil
}

func (s *Server) createNote(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	var req noteReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if err := validNote(req.Blob); err != nil {
		return nil, err
	}
	if n, err := s.store.CountNotes(u.ID); err != nil {
		return nil, err
	} else if n >= maxNoteCount {
		return nil, badRequest("笔记数量已达上限(1000 条)")
	}
	return s.store.CreateNote(u.ID, req.Blob)
}

func noteID(r *http.Request) (int64, error) {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil {
		return 0, badRequest("id 不对")
	}
	return id, nil
}

func (s *Server) updateNote(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	var req noteReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if err := validNote(req.Blob); err != nil {
		return nil, err
	}
	id, err := noteID(r)
	if err != nil {
		return nil, err
	}
	updated, ok, exists, err := s.store.UpdateNote(u.ID, id, req.BaseUpdated, req.Blob)
	switch {
	case err != nil:
		return nil, err
	case !exists:
		return nil, fail(http.StatusNotFound, "not_found", "这条笔记已被删除")
	case !ok:
		return nil, fail(http.StatusConflict, "conflict", "这条笔记已在其他设备上修改过,请刷新后再改")
	}
	return map[string]any{"id": id, "updated": updated}, nil
}

func (s *Server) deleteNote(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	id, err := noteID(r)
	if err != nil {
		return nil, err
	}
	return nil, s.store.DeleteNote(u.ID, id)
}
