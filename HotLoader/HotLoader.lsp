;;; ---------------------------------------------------------------------------
;;; HotLoader.lsp - AutoLISP front end for HotLoader.dll
;;; Reload a .NET plugin without restarting AutoCAD (AutoCAD 2025+).
;;;
;;; AutoLISP cannot unload a .NET assembly by itself. This file drives
;;; HotLoader.dll, which does the unload/reload, and NETLOADs it for you
;;; when needed.
;;;
;;; Commands
;;;   HL      pick a plugin DLL and load it (path is remembered, even after restart)
;;;   HR      reload the plugin from the same path (after you rebuild it)
;;;   HU      unload the plugin
;;;   HLIST   show the loaded plugin and its commands
;;;
;;; From your own LISP / scripts
;;;   (hot:load "C:/Dev/MyPlugin/bin/Debug/net8.0-windows/MyPlugin.dll")
;;;   (hot:reload)
;;;   (hot:unload)
;;;
;;; Setup
;;;   1. Set *hot:loader* below to where HotLoader.dll is.
;;;   2. Put that folder in TRUSTEDPATHS (or AutoCAD asks on each NETLOAD).
;;;   3. Load this file with APPLOAD (add it to the Startup Suite, or
;;;      (load "HotLoader.lsp") in acaddoc.lsp, to have it in every drawing).
;;; ---------------------------------------------------------------------------

(vl-load-com)

;;; >>> EDIT THIS: full path of HotLoader.dll <<<
(setq *hot:loader* "C:/Dev/HotLoader/bin/Release/net8.0-windows/HotLoader.dll")

;;; Registry key for the remembered plugin path (survives restarts)
(setq *hot:envkey* "HotLoaderPluginPath")


;;; ---------------------------------------------------------------------------
;;; helpers
;;; ---------------------------------------------------------------------------

;; Run FN (a quoted lambda) with CMDECHO off and an error handler that
;; always puts CMDECHO and *error* back.
(defun hot:quiet (fn / *error* oldecho result)
  (setq oldecho (getvar "CMDECHO"))
  (defun *error* (msg)
    (setvar "CMDECHO" oldecho)
    (if (not (wcmatch (strcase msg) "*CANCEL*,*QUIT*,*EXIT*"))
      (prompt (strcat "\nHotLoader error: " msg)))
    (princ))
  (setvar "CMDECHO" 0)
  (setq result (apply fn nil))
  (setvar "CMDECHO" oldecho)
  result)

;; Windows-style path (HotLoader passes it to File.Exists)
(defun hot:winpath (p) (vl-string-translate "/" "\\" p))

;; Is HotLoader.dll already loaded in this AutoCAD session?
(defun hot:loaded-p () (and (getcname "-HOTLOAD") T))

;; NETLOAD HotLoader.dll if it is not loaded yet. Returns T when ready.
(defun hot:ensure ()
  (cond
    ((hot:loaded-p) T)
    ((not (findfile *hot:loader*))
     (prompt (strcat "\nHotLoader.dll not found: " *hot:loader*
                     "\nEdit *hot:loader* in HotLoader.lsp."))
     nil)
    (T
     (hot:quiet '(lambda () (command "_.NETLOAD" (hot:winpath *hot:loader*))))
     (if (hot:loaded-p)
       T
       (progn
         (prompt "\nNETLOAD of HotLoader.dll failed (check SECURELOAD / TRUSTEDPATHS).")
         nil)))))

;; Remembered plugin path, or nil
(defun hot:saved-path (/ p)
  (setq p (getenv *hot:envkey*))
  (if (and p (/= p "")) p))


;;; ---------------------------------------------------------------------------
;;; API
;;; ---------------------------------------------------------------------------

;; Load (or reload) the plugin at PATH. HOTLOAD always unloads the
;; previous version first, so this is also the reload.
(defun hot:load (path / full)
  (cond
    ((not (and path (setq full (findfile path))))
     (prompt (strcat "\nPlugin DLL not found: " (if path path "(none)")))
     nil)
    ((hot:ensure)
     (setq full (hot:winpath full))
     (setenv *hot:envkey* full)
     (hot:quiet '(lambda () (command "-HOTLOAD" full)))
     T)))

;; Reload the remembered plugin
(defun hot:reload (/ p)
  (if (setq p (hot:saved-path))
    (hot:load p)
    (progn (prompt "\nNo plugin remembered yet. Use HL first.") nil)))

;; Unload the plugin
(defun hot:unload ()
  (if (hot:loaded-p)
    (progn (hot:quiet '(lambda () (command "HOTUNLOAD"))) T)
    (progn (prompt "\nHotLoader is not loaded, nothing to unload.") nil)))


;;; ---------------------------------------------------------------------------
;;; commands
;;; ---------------------------------------------------------------------------

(defun c:HL (/ p)
  (setq p (getfiled "Select plugin DLL to hot-load"
                    (cond ((hot:saved-path)) (""))
                    "dll" 0))
  (if p (hot:load p))
  (princ))

(defun c:HR ()
  (hot:reload)
  (princ))

(defun c:HU ()
  (hot:unload)
  (princ))

(defun c:HLIST ()
  (if (hot:ensure) (command "HOTLIST"))
  (princ))


(prompt "\nHotLoader.lsp loaded: HL = load, HR = reload, HU = unload, HLIST = list.")
(princ)
