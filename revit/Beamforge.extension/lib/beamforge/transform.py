# -*- coding: utf-8 -*-
"""Single shared plan image <-> world (ft) transform for Beamforge pyRevit panel.
Mirrors src/Beamforge.Core/Geometry/PlanTransform.cs and wwwroot/transform.js.
"""
import math


class PlanTransform(object):
    def __init__(self, pixels_per_foot, origin_x_px, origin_y_px, image_w_px=None, image_h_px=None, rotation_deg=0.0, flip_y=False):
        ppf = float(pixels_per_foot)
        if ppf <= 0.0:
            raise ValueError("pixels_per_foot must be positive; silent defaults are disallowed.")
        self.pixels_per_foot = ppf
        self.origin_x_px = float(origin_x_px)
        self.origin_y_px = float(origin_y_px)
        self.image_w_px = int(image_w_px) if image_w_px else None
        self.image_h_px = int(image_h_px) if image_h_px else None
        self.rotation_deg = float(rotation_deg or 0.0)
        self.flip_y = bool(flip_y)
        rad = math.radians(self.rotation_deg)
        self._cos = math.cos(rad)
        self._sin = math.sin(rad)

    @classmethod
    def from_scale(cls, scale):
        if not scale:
            return None
        ppf = scale.get("pixelsPerFoot")
        origin = scale.get("originPx")
        img = scale.get("imageSizePx")
        if ppf is None or float(ppf) <= 0.0 or not origin:
            return None
        return cls(
            ppf,
            origin.get("x", 0.0),
            origin.get("y", 0.0),
            img.get("width") if img else None,
            img.get("height") if img else None,
            scale.get("rotationDeg", 0.0),
            scale.get("flipY", False),
        )

    def image_to_world(self, ix, iy):
        dx = (float(ix) - self.origin_x_px) / self.pixels_per_foot
        raw_dy = (float(iy) - self.origin_y_px) / self.pixels_per_foot
        dy = -raw_dy if self.flip_y else raw_dy
        return (
            dx * self._cos + dy * self._sin,
            -dx * self._sin + dy * self._cos,
        )

    def world_to_image(self, wx, wy):
        x = float(wx)
        y = float(wy)
        rx = x * self._cos - y * self._sin
        ry = x * self._sin + y * self._cos
        dy = -ry if self.flip_y else ry
        return (
            self.origin_x_px + rx * self.pixels_per_foot,
            self.origin_y_px + dy * self.pixels_per_foot,
        )
