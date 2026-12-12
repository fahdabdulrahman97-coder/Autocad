;;; DimPolyline.lsp
;;; Command: DIMPL
;;; Dimensions every segment of one or more 2D polylines (LWPOLYLINE or
;;; old-style 2D POLYLINE).
;;;   - Straight segments -> aligned dimension
;;;   - Arc segments      -> arc length dimension
;;; Dimensions go on the Outside (default) or Inside of each shape. For an
;;; open polyline, "outside" means away from the imaginary closing line.
;;; Uses the current dimension style and layer. Everything undoes in one step.

(vl-load-com)

;; ---------- small vector helpers ----------
(defun dpl:v+ (a b) (mapcar '+ a b))
(defun dpl:v- (a b) (mapcar '- a b))
(defun dpl:v* (a k) (mapcar '(lambda (x) (* x k)) a))
(defun dpl:unit (v / l)
  (setq l (distance '(0.0 0.0 0.0) v))
  (if (> l 1e-12) (dpl:v* v (/ 1.0 l)) v)
)
(defun dpl:3d (p) (list (car p) (cadr p) (if (caddr p) (caddr p) 0.0)))
(defun dpl:tan (x) (/ (sin x) (cos x)))

;; Center of a bulged segment p1->p2
(defun dpl:arc-center (p1 p2 b / th c m ln h)
  (setq th (* 4.0 (atan b))
        c  (distance p1 p2)
        m  (dpl:v* (dpl:v+ p1 p2) 0.5)
        ln (dpl:unit (list (- (cadr p1) (cadr p2)) (- (car p2) (car p1)) 0.0)) ; left normal
        h  (/ (* 0.5 c) (dpl:tan (* 0.5 th)))
  )
  (dpl:v+ m (dpl:v* ln h))
)

;; Signed area (including arc segments). > 0 means counter-clockwise.
;; Open polylines are treated as closed by a straight line.
(defun dpl:signed-area (obj nseg / a i p1 p2 b th r)
  (setq a 0.0 i 0)
  (repeat nseg
    (setq p1 (vlax-curve-getPointAtParam obj i)
          p2 (vlax-curve-getPointAtParam obj (1+ i))
          b  (vla-GetBulge obj i)
          a  (+ a (* 0.5 (- (* (car p1) (cadr p2)) (* (car p2) (cadr p1))))))
    (if (and (/= b 0.0) (> (distance p1 p2) 1e-10))
      (setq th (* 4.0 (atan b))
            r  (/ (distance p1 p2) (* 2.0 (sin (* 0.5 th))))
            a  (+ a (* 0.5 r r (- th (sin th)))))
    )
    (setq i (1+ i))
  )
  (if (not (vlax-curve-isClosed obj))
    (setq p1 (vlax-curve-getEndPoint obj)
          p2 (vlax-curve-getStartPoint obj)
          a  (+ a (* 0.5 (- (* (car p1) (cadr p2)) (* (car p2) (cadr p1))))))
  )
  a
)

;; Dimension one polyline
(defun dpl:dim-pline (spc obj off inside / nseg side i p1 p2 pm d n b dp cen r cnt)
  (setq nseg (fix (+ 0.5 (vlax-curve-getEndParam obj)))
        ;; right of travel direction is outside for a CCW shape
        side (* (if (minusp (dpl:signed-area obj nseg)) -1.0 1.0)
                (if inside -1.0 1.0))
        i 0 cnt 0)
  (repeat nseg
    (setq p1 (dpl:3d (vlax-curve-getPointAtParam obj i))
          p2 (dpl:3d (vlax-curve-getPointAtParam obj (1+ i))))
    (if (> (distance p1 p2) 1e-8)
      (progn
        (setq pm (dpl:3d (vlax-curve-getPointAtParam obj (+ i 0.5)))
              d  (vlax-curve-getFirstDeriv obj (+ i 0.5))
              n  (dpl:v* (dpl:unit (list (cadr d) (- (car d)) 0.0)) side)
              dp (dpl:v+ pm (dpl:v* n off))
              b  (vla-GetBulge obj i))
        (if (equal b 0.0 1e-10)
          ;; straight segment
          (vla-AddDimAligned spc (vlax-3d-point p1) (vlax-3d-point p2) (vlax-3d-point dp))
          ;; arc segment
          (progn
            (setq cen (dpl:3d (dpl:arc-center p1 p2 b))
                  r   (distance cen pm))
            ;; don't push the dim line through the arc center
            (if (and (< (distance cen dp) r) (> off (* 0.8 r)))
              (setq dp (dpl:v- pm (dpl:v* n off)))
            )
            (if (minusp b) (setq d p1 p1 p2 p2 d)) ; arc dim runs CCW
            (vla-AddDimArc spc (vlax-3d-point cen) (vlax-3d-point p1)
                               (vlax-3d-point p2) (vlax-3d-point dp))
          )
        )
        (setq cnt (1+ cnt))
      )
    )
    (setq i (1+ i))
  )
  cnt
)

(defun c:DIMPL ( / *error* doc spc ss off mode defoff i obj total)
  (setq doc (vla-get-ActiveDocument (vlax-get-acad-object)))
  (defun *error* (msg)
    (vla-EndUndoMark doc)
    (if (not (wcmatch (strcase msg) "*CANCEL*,*QUIT*,*EXIT*"))
      (princ (strcat "\nError: " msg)))
    (princ)
  )

  (princ "\nSelect polylines to dimension: ")
  (if (setq ss (ssget '((0 . "LWPOLYLINE,POLYLINE"))))
    (progn
      (setq defoff (cond (*dpl-off*)
                         ((* 2.0 (getvar 'DIMTXT)
                             (if (> (getvar 'DIMSCALE) 0) (getvar 'DIMSCALE) 1.0)))))
      (setq off (getdist (strcat "\nDimension offset distance <" (rtos defoff) ">: ")))
      (setq *dpl-off* (if off off defoff))

      (initget "Outside Inside")
      (setq mode (cond ((getkword "\nPlace dimensions [Outside/Inside] <Outside>: "))
                       ("Outside")))

      (setq spc (if (and (= 0 (getvar 'TILEMODE)) (= 1 (getvar 'CVPORT)))
                  (vla-get-PaperSpace doc)
                  (vla-get-ModelSpace doc)))

      (vla-StartUndoMark doc)
      (setq i 0 total 0)
      (repeat (sslength ss)
        (setq obj (vlax-ename->vla-object (ssname ss i)))
        ;; skip 3D polylines and meshes
        (if (member (vla-get-ObjectName obj) '("AcDbPolyline" "AcDb2dPolyline"))
          (setq total (+ total (dpl:dim-pline spc obj *dpl-off* (= mode "Inside"))))
        )
        (setq i (1+ i))
      )
      (vla-EndUndoMark doc)
      (princ (strcat "\n" (itoa total) " dimension(s) created."))
    )
  )
  (princ)
)

(princ "\nDimPolyline loaded. Type DIMPL to run.")
(princ)
