## Notes for the next release

- Use per-sample multipath calculations,
  instead of interpolating them at the physics update rate.

- Fix specular midpoint math for multipath.
  It turns out the point where two rays meet on a sphere is different than on a flat plane.
