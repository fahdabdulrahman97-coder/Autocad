;;; ------------------------------------------------------------------------
;;; AutoNameAreas.lsp
;;; Command: AUTONAME
;;;
;;; Name closed areas by type:
;;;   1. Type the letter for a type (A, B, C ...)
;;;   2. Select the areas of that type
;;;   3. They are numbered 1, 2, 3 ... in reading order
;;;      (top row first, left to right)  ->  A1, A2, A3 ...
;;;   4. Repeat with the next letter. Press Enter to accept the suggested
;;;      letter; type . (a full stop) to finish.
;;;
;;; If a letter has already been used in the drawing, numbering continues
;;; from the highest existing number (A1..A4 exist -> new ones start at A5).
;;;
;;; Each label is a middle-centred TEXT at the area's true centroid, on layer
;;; "AREA_LABELS", and is joined to its outline in an AutoCAD GROUP named
;;; AREA_<label> (e.g. AREA_A1), so moving, copying or erasing the area takes
;;; its label with it. Ctrl+Shift+A toggles group selection on/off.
;;;
;;; Works with closed LWPOLYLINE / POLYLINE, CIRCLE, ELLIPSE, closed SPLINE
;;; and REGION objects. Open or self-intersecting shapes are skipped.
;;;
;;; Load:  APPLOAD -> AutoNameAreas.lsp   (or drag the file into the drawing)
;;; Run:   AUTONAME
;;; ------------------------------------------------------------------------

(vl-load-com)

(setq *an:layer* "AREA_LABELS")

;; Bounding box as ((minx miny minz) (maxx maxy maxz)), or nil
(defun an:bbox (obj / mn mx)
  (if (not (vl-catch-all-error-p
             (vl-catch-all-apply 'vla-getboundingbox (list obj 'mn 'mx))))
    (list (vlax-safearray->list mn) (vlax-safearray->list mx))))

;; True centroid: build a temporary region from the curve, read it, delete it.
(defun an:centroid (obj spc / reg c)
  (if (= (vla-get-objectname obj) "AcDbRegion")
    (vlax-get obj 'Centroid)
    (progn
      (setq reg (vl-catch-all-apply 'vlax-invoke (list spc 'AddRegion (list obj))))
      (if (and reg (not (vl-catch-all-error-p reg)))
        (progn
          (setq c (vlax-get (car reg) 'Centroid))
          (foreach r reg (vla-delete r))
          c)))))

(defun an:mklayer (name)
  (if (not (tblsearch "LAYER" name))
    (entmake (list '(0 . "LAYER")
                   '(100 . "AcDbSymbolTableRecord")
                   '(100 . "AcDbLayerTableRecord")
                   (cons 2 name) '(70 . 0) '(62 . 1)))))

(defun an:groupexists (grps name)
  (not (vl-catch-all-error-p (vl-catch-all-apply 'vla-item (list grps name)))))

;; Make a group of the given objects. If the name is taken
;; a suffix is added: AREA_A1_2, AREA_A1_3 ...
(defun an:group (grps name objs / nm k arr grp)
  (setq nm name k 1)
  (while (an:groupexists grps nm)
    (setq k (1+ k) nm (strcat name "_" (itoa k))))
  (setq arr (vlax-make-safearray vlax-vbobject (cons 0 (1- (length objs)))))
  (vlax-safearray-fill arr objs)
  (setq grp (vla-add grps nm))
  (vla-appenditems grp arr)
  grp)

;; Highest number already used with this prefix in existing labels (0 if none)
(defun an:maxnum (prefix / ss i val rest hi)
  (setq hi 0)
  (if (setq ss (ssget "_X" (list '(0 . "TEXT") (cons 8 *an:layer*))))
    (repeat (setq i (sslength ss))
      (setq val (strcase (cdr (assoc 1 (entget (ssname ss (setq i (1- i))))))))
      (if (and (> (strlen val) (strlen prefix))
               (= (substr val 1 (strlen prefix)) prefix))
        (progn
          (setq rest (substr val (1+ (strlen prefix))))
          (if (and (wcmatch rest "#*")
                   (= (itoa (atoi rest)) rest))
            (setq hi (max hi (atoi rest))))))))
  hi)

;; Next default letter: A -> B ... Y -> Z; anything else stays the same
(defun an:nextletter (s)
  (if (and (= (strlen s) 1) (< 64 (ascii s) 90))
    (chr (1+ (ascii s)))
    s))

;; Label one selection set with prefix + 1,2,3... Returns count labelled.
(defun an:labelset (ss prefix ht spc grps / i obj c bb items skipped sumH avg
                      tol rows cur rowY num lbl pt txt h)
  (setq skipped 0 sumH 0.0)
  (repeat (setq i (sslength ss))
    (setq obj (vlax-ename->vla-object (ssname ss (setq i (1- i)))))
    (if (and (setq c (an:centroid obj spc)) (setq bb (an:bbox obj)))
      (setq items (cons (list obj (car c) (cadr c)) items)
            sumH  (+ sumH (min (- (car (cadr bb)) (car (car bb)))
                               (- (cadr (cadr bb)) (cadr (car bb))))))
      (setq skipped (1+ skipped))))
  (if (> skipped 0)
    (princ (strcat "\n  Skipped " (itoa skipped) " object(s) that are not closed areas.")))
  (if items
    (progn
      (setq avg (/ sumH (length items))
            tol (* 0.5 avg)               ; same row if centroids within this Y
            h   (if ht ht (* 0.2 avg)))   ; auto text height if none given
      ;; reading order: rows top -> bottom, each row left -> right
      (setq items (vl-sort items '(lambda (a b) (> (caddr a) (caddr b))))
            rowY  (caddr (car items)))
      (foreach it items
        (if (> (- rowY (caddr it)) tol)
          (setq rows (cons cur rows) cur nil rowY (caddr it)))
        (setq cur (cons it cur)))
      (setq rows (reverse (cons cur rows))
            num  (an:maxnum prefix))
      (foreach row rows
        (foreach it (vl-sort row '(lambda (a b) (< (cadr a) (cadr b))))
          (setq num (1+ num)
                lbl (strcat prefix (itoa num))
                pt  (list (cadr it) (caddr it) 0.0)
                txt (entmakex (list '(0 . "TEXT")
                                    '(100 . "AcDbEntity")
                                    (cons 8 *an:layer*)
                                    '(100 . "AcDbText")
                                    (cons 10 pt)
                                    (cons 40 h)
                                    (cons 1 lbl)
                                    '(72 . 1)
                                    (cons 11 pt)
                                    '(100 . "AcDbText")
                                    '(73 . 2))))
          (if txt
            (an:group grps (strcat "AREA_" lbl)
                      (list (car it) (vlax-ename->vla-object txt))))))
      (length items))
    0))

(defun c:AUTONAME (/ doc spc grps ht prefix def ss n)
  (setq doc  (vla-get-activedocument (vlax-get-acad-object))
        spc  (if (= (getvar "CVPORT") 1)
               (vla-get-paperspace doc)
               (vla-get-modelspace doc))
        grps (vla-get-groups doc)
        def  "A")
  (an:mklayer *an:layer*)

  (initget 6)
  (setq ht (getdist "\nText height <auto>: "))

  (vla-startundomark doc)
  (while (and (setq prefix (strcase (getstring (strcat "\nLetter for this type <"
                                                       def "> (type . to finish): "))))
              (/= prefix "."))
    (if (= prefix "") (setq prefix def))
    (princ (strcat "\nSelect areas for type " prefix ": "))
    (if (setq ss (ssget '((0 . "LWPOLYLINE,POLYLINE,CIRCLE,ELLIPSE,SPLINE,REGION"))))
      (progn
        (setq n (an:labelset ss prefix ht spc grps))
        (princ (strcat "\n  Named " (itoa n) " area(s) as type " prefix "."))
        (setq def (an:nextletter prefix)))
      (princ "\n  Nothing selected.")))
  (vla-endundomark doc)
  (princ "\nDone.")
  (princ))

(princ "\nAutoNameAreas loaded. Type AUTONAME to run.")
(princ)
