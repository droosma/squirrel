# The Squirrel mascot and the forest scenes. blender -b --python sq.py -- <state> <frames|frames@a-b|single:u[,u...]> <outdir> <w> <h> <spp>
import bpy, bmesh, math, sys, os, random
from mathutils import Vector, Matrix, Euler, noise
A = sys.argv[sys.argv.index('--')+1:]
STATE, WHICH, OUT, W, H, SPP = A[0], A[1], A[2], int(A[3]), int(A[4]), int(A[5])
bpy.ops.wm.read_factory_settings(use_empty=True)
S = bpy.context.scene; C = bpy.context
def lin(h):
    h = h.lstrip('#'); c = [int(h[i:i+2], 16)/255 for i in (0, 2, 4)]
    return tuple(x/12.92 if x <= .04045 else ((x+.055)/1.055)**2.4 for x in c)
V = Vector
def lerp(a, b, t): return a+(b-a)*t
def smooth(a, b, x): t = max(0, min(1, (x-a)/(b-a))); return t*t*(3-2*t)
def link(o): S.collection.objects.link(o); return o
def empty(name, loc=(0, 0, 0), parent=None):
    o = link(bpy.data.objects.new(name, None)); o.location = loc; o.parent = parent; return o

# ---------- materials
def mat(name): m = bpy.data.materials.new(name); m.use_nodes = True; return m, m.node_tree.nodes, m.node_tree.links
def pbr(name, col, rough=.5, metal=0, coat=0, sss=0, bump=0, scale=20, spec=.5, var=0):
    m, n, l = mat(name); p = n['Principled BSDF']; p.inputs['Base Color'].default_value = (*lin(col), 1)
    p.inputs['Roughness'].default_value = rough; p.inputs['Metallic'].default_value = metal; p.inputs['Coat Weight'].default_value = coat
    p.inputs['Coat Roughness'].default_value = .08; p.inputs['Specular IOR Level'].default_value = spec
    if sss: p.inputs['Subsurface Weight'].default_value = sss; p.inputs['Subsurface Radius'].default_value = (.08, .04, .02)
    if bump or var:
        t = n.new('ShaderNodeTexNoise'); t.inputs['Scale'].default_value = scale; t.inputs['Detail'].default_value = 8
        c = n.new('ShaderNodeTexCoord'); l.new(c.outputs['Object'], t.inputs['Vector'])
        if bump:
            b = n.new('ShaderNodeBump'); b.inputs['Strength'].default_value = bump; b.inputs['Distance'].default_value = .02
            l.new(t.outputs['Fac'], b.inputs['Height']); l.new(b.outputs['Normal'], p.inputs['Normal'])
        if var:
            r = n.new('ShaderNodeValToRGB'); a = lin(col)
            r.color_ramp.elements[0].position = .3; r.color_ramp.elements[1].position = .7
            r.color_ramp.elements[0].color = (*[x*(1-var) for x in a], 1); r.color_ramp.elements[1].color = (*[min(1, x*(1+var)) for x in a], 1)
            l.new(t.outputs['Fac'], r.inputs['Fac']); l.new(r.outputs['Color'], p.inputs['Base Color'])
    return m
def hairmat(name, tip=1.35, rough=.38, base=None):
    m, n, l = mat(name); n.remove(n['Principled BSDF']); out = n['Material Output']
    h = n.new('ShaderNodeBsdfHairPrincipled'); h.parametrization = 'COLOR'; h.inputs['Roughness'].default_value = rough; h.inputs['Radial Roughness'].default_value = .5
    if 'Coat' in h.inputs: h.inputs['Coat'].default_value = .15
    if 'Random Roughness' in h.inputs: h.inputs['Random Roughness'].default_value = .2
    i = n.new('ShaderNodeHairInfo')
    if base: src = n.new('ShaderNodeRGB'); src.outputs[0].default_value = (*lin(base), 1); so = src.outputs[0]
    else: src = n.new('ShaderNodeAttribute'); src.attribute_name = 'Col'; so = src.outputs['Color']
    r = n.new('ShaderNodeMapRange'); r.inputs['To Min'].default_value = .72; r.inputs['To Max'].default_value = tip; l.new(i.outputs['Intercept'], r.inputs['Value'])
    q = n.new('ShaderNodeMapRange'); q.inputs['To Min'].default_value = .78; q.inputs['To Max'].default_value = 1.18; l.new(i.outputs['Random'], q.inputs['Value'])
    k = n.new('ShaderNodeMath'); k.operation = 'MULTIPLY'; l.new(r.outputs['Result'], k.inputs[0]); l.new(q.outputs['Result'], k.inputs[1])
    v = n.new('ShaderNodeVectorMath'); v.operation = 'SCALE'; l.new(so, v.inputs[0]); l.new(k.outputs[0], v.inputs['Scale']); l.new(v.outputs[0], h.inputs['Color'])
    l.new(h.outputs[0], out.inputs['Surface']); return m
def skinmat(name):
    m, n, l = mat(name); a = n.new('ShaderNodeAttribute'); a.attribute_name = 'Col'; p = n['Principled BSDF']; p.inputs['Roughness'].default_value = .8
    v = n.new('ShaderNodeVectorMath'); v.operation = 'SCALE'; v.inputs['Scale'].default_value = .6; l.new(a.outputs['Color'], v.inputs[0]); l.new(v.outputs[0], p.inputs['Base Color']); return m
FUR, DARKF, CREAM, TIP = lin('#c4622a'), lin('#8a3d18'), lin('#f6dfb4'), lin('#e9a35a')
M_HAIR, M_TAIL, M_SKIN = hairmat('fur'), hairmat('tailfur', 1.75, .34), skinmat('skin')
M_EYE = pbr('eye', '#1a0d07', .06, coat=1, spec=.8); M_IRIS = pbr('iris', '#5b2f12', .15, coat=1)
M_NOSE = pbr('nose', '#5a2a22', .32, coat=.4, sss=.2); M_PAW = pbr('paw', '#8c5139', .55, sss=.25)
M_GLINT, n_, l_ = mat('glint'); n_['Principled BSDF'].inputs['Emission Color'].default_value = (1, .97, .9, 1); n_['Principled BSDF'].inputs['Emission Strength'].default_value = 4
M_NUT = pbr('nut', '#b9742c', .28, coat=.6, var=.28, scale=7, bump=.05); M_CAP = pbr('cap', '#5f3b1d', .75, bump=.5, scale=60, var=.35); M_STEM = pbr('stem', '#4b2f17', .8, bump=.5, scale=30)
M_LEATHER = pbr('leather', '#7a4524', .48, bump=.35, scale=70, var=.18); M_BRASS = pbr('brass', '#d9a441', .24, metal=1)
M_SOIL = pbr('soil', '#5b3a22', .95, bump=1, scale=26, var=.45); M_CLOD = pbr('clod', '#6a4427', .95, bump=.9, scale=30, var=.35)
M_MOSS = pbr('moss', '#4f6b24', .95, bump=.6, scale=30, var=.4); M_GRASS = hairmat('grass', 1.7, .4, '#4c7a22'); M_LEAF = pbr('leaf', '#7fb236', .4, sss=.3, bump=.1, var=.15, scale=9)
M_LASH = pbr('lash', '#2a140b', .6); M_TOOTH = pbr('tooth', '#fff4dc', .25, coat=.4)

# ---------- mesh builders
def mesh_obj(name, bm, m, parent=None, sm=True):
    me = bpy.data.meshes.new(name); bm.to_mesh(me); bm.free(); o = link(bpy.data.objects.new(name, me)); o.parent = parent
    if m: me.materials.append(m)
    if sm:
        for p in me.polygons: p.use_smooth = True
    return o
def ball(name, r, m, loc=(0, 0, 0), parent=None, seg=32, rot=(0, 0, 0)):
    bm = bmesh.new(); bmesh.ops.create_uvsphere(bm, u_segments=seg, v_segments=seg//2, radius=1)
    r = (r, r, r) if isinstance(r, (int, float)) else r
    bmesh.ops.scale(bm, vec=r, verts=bm.verts); o = mesh_obj(name, bm, m, parent); o.location = loc; o.rotation_euler = rot; return o
def blob(name, parts, voxel, m, parent=None, smooth_n=6):
    bm = bmesh.new()
    for loc, r, rot in parts:
        g = bmesh.ops.create_uvsphere(bm, u_segments=28, v_segments=16, radius=1); vs = g['verts']
        bmesh.ops.scale(bm, vec=r, verts=vs); bmesh.ops.rotate(bm, cent=(0, 0, 0), matrix=Euler(rot).to_matrix(), verts=vs); bmesh.ops.translate(bm, vec=loc, verts=vs)
    o = mesh_obj(name, bm, m, parent); C.view_layer.objects.active = o
    k = o.modifiers.new('r', 'REMESH'); k.mode = 'VOXEL'; k.voxel_size = voxel; k = o.modifiers.new('s', 'SMOOTH'); k.factor = .6; k.iterations = smooth_n
    dg = C.evaluated_depsgraph_get(); me = bpy.data.meshes.new_from_object(o.evaluated_get(dg)); o.modifiers.clear(); o.data = me
    for p in me.polygons: p.use_smooth = True
    return o
def paint(o, f):
    a = o.data.color_attributes.new('Col', 'BYTE_COLOR', 'CORNER')
    for lp in o.data.loops: a.data[lp.index].color_srgb = (0, 0, 0, 1); a.data[lp.index].color = (*f(o.data.vertices[lp.vertex_index].co), 1)
def density(o, f, name='d'):
    g = o.vertex_groups.new(name=name)
    for v in o.data.vertices: g.add([v.index], max(0, min(1, f(v.co, v.normal))), 'REPLACE')
    return g.name
def hair(o, count, length, kids, m, align=(0, 0, 0), dens=None, leng=None, brown=.02, root=.9, tip=.05, clump=.25, rough=.012, norm=1., seed=1, rad=.0042):
    o.data.materials.append(m); o.modifiers.new('hair', 'PARTICLE_SYSTEM'); ps = o.particle_systems[-1]; ps.seed = seed; s = ps.settings
    s.type = 'HAIR'; s.use_advanced_hair = True; s.count = count; s.hair_step = 4; s.display_step = 4; s.render_step = 4
    s.emit_from = 'FACE'; s.use_emit_random = True; s.use_even_distribution = True
    s.normal_factor = norm*length/4  # hair_length is normal_factor * 4: every start speed is a length / 4
    s.object_align_factor = [x*length/4 for x in align]; s.brownian_factor = brown*length/4
    s.child_type = 'INTERPOLATED'; s.rendered_child_count = kids; s.child_length = 1; s.clump_factor = clump; s.clump_shape = -.2
    s.roughness_1 = rough; s.roughness_1_size = .6; s.roughness_endpoint = rough*1.2; s.roughness_2 = rough*1.5; s.roughness_2_size = .3
    s.radius_scale = 1; s.root_radius = rad; s.tip_radius = rad*tip; s.shape = .1; s.material = len(o.data.materials); s.use_hair_bspline = True
    if dens: ps.vertex_group_density = dens
    if leng: ps.vertex_group_length = leng
    return ps
class Tube:  # a closed tube along a path, constant topology, so hair stays put when it moves
    def __init__(s, name, rings, seg, m, parent):
        s.r, s.n = rings, seg; bm = bmesh.new()
        vs = [[bm.verts.new((i*.01, math.cos(2*math.pi*j/seg), math.sin(2*math.pi*j/seg))) for j in range(seg)] for i in range(rings)]
        for i in range(rings-1):
            for j in range(seg): bm.faces.new((vs[i][j], vs[i+1][j], vs[i+1][(j+1) % seg], vs[i][(j+1) % seg]))
        bm.faces.new(vs[0]); bm.faces.new(vs[-1][::-1]); s.o = mesh_obj(name, bm, m, parent)
    def set(s, path, rad, flat=1):
        pts = [path(i/(s.r-1)) for i in range(s.r)]; up = V((0, 1, 0)); co = []
        for i, p in enumerate(pts):
            t = (pts[min(i+1, s.r-1)]-pts[max(i-1, 0)]).normalized(); b = t.cross(up)
            b = b.normalized() if b.length > 1e-4 else V((0, 0, 1)); u = b.cross(t).normalized(); r = rad(i/(s.r-1))
            for j in range(s.n): a = 2*math.pi*j/s.n; co += (p+b*math.cos(a)*r+u*math.sin(a)*r*flat)[:]
        s.o.data.vertices.foreach_set('co', co); s.o.data.update()
def bez(pts):
    def f(t):
        p = [V(q) for q in pts]
        while len(p) > 1: p = [a.lerp(b, t) for a, b in zip(p, p[1:])]
        return p[0]
    return f
def catmull(pts):
    P = [V(p) for p in pts]; P = [P[0]*2-P[1]]+P+[P[-1]*2-P[-2]]; n = len(P)-3
    def f(t):
        x = min(t*n, n-1e-6); i = int(x); u = x-i; a, b, c, d = P[i:i+4]
        return .5*((2*b)+(c-a)*u+(2*a-5*b+4*c-d)*u*u+(3*b-a-3*c+d)*u**3)
    return f

# ---------- the squirrel. Built facing +X; root turns it to the camera.
root = empty('root'); hipE = empty('hip', (0, 0, .1), root)
body = blob('body', [((0, 0, .32), (.35, .33, .36), (0, 0, 0)), ((.05, 0, .62), (.27, .26, .3), (0, .12, 0)), ((.1, 0, .82), (.19, .2, .16), (0, 0, 0)),
    ((.1, .23, .2), (.27, .14, .25), (0, -.25, .1)), ((.1, -.23, .2), (.27, .14, .25), (0, -.25, -.1))], .03, M_SKIN, hipE)
def bodycol(c):
    f = smooth(.02, .2, c.x-abs(c.y)*.75-(.1 if c.z < .2 else 0)); k = smooth(.9, .3, c.z)
    b = [lerp(a, d, k*.35) for a, d in zip(FUR, DARKF)]; return [lerp(a, d, f) for a, d in zip(b, CREAM)]
paint(body, bodycol)
hair(body, 5200, .085, 14, M_HAIR, (-.1, 0, -.75), brown=.12)
neck = empty('neck', (.1, 0, .9), hipE); neck.scale = (1.16,)*3
headparts = [((.04, 0, .2), (.29, .275, .26), (0, 0, 0)), ((.27, 0, .11), (.14, .12, .095), (0, .1, 0)), ((.14, .15, .1), (.15, .13, .13), (0, 0, 0)), ((.14, -.15, .1), (.15, .13, .13), (0, 0, 0)), ((-.02, 0, .02), (.17, .17, .16), (0, 0, 0))]
head = blob('head', headparts, .024, M_SKIN, neck, 5)
EY = [V((.235, s*.172, .235)) for s in (1, -1)]
def headcol(c):
    low = smooth(.13, .03, c.z-.02+abs(c.y)*.1)*smooth(.0, .16, c.x)
    ring = max(smooth(.15, .1, (c-e).length) for e in EY)*.85; muz = smooth(.3, .36, c.x)*.3
    f = max(low, ring, muz); top = smooth(.25, .45, c.z)*.35; b = [lerp(a, d, top) for a, d in zip(FUR, DARKF)]
    return [lerp(a, d, f) for a, d in zip(b, CREAM)]
paint(head, headcol)
hd = density(head, lambda c, n: 0 if (c-V((.4, 0, .15))).length < .055 or min((c-e).length for e in EY) < .088 else 1)
hl = density(head, lambda c, n: lerp(1, .32, smooth(.12, .3, c.x)), 'l')
hair(head, 5200, .075, 14, M_HAIR, (-1.0, 0, -.1), hd, hl, brown=.08, rad=.0036)
eyes, lids = [], []
for i, e in enumerate(EY):
    s = 1 if i == 0 else -1
    ee = empty('e', e, neck); ee.rotation_euler = (0, 0, s*.72)
    ball('eyeball', (.088, .092, .1), M_EYE, (-.022, 0, 0), ee, 40)
    g = ball('g1', (.006, .02, .024), M_GLINT, (.0555, .028, .036), ee, 16); g = ball('g2', (.004, .009, .009), M_GLINT, (.06, -.026, -.03), ee, 12)
    lid = blob('lid', [((0, 0, 0), (.094, .098, .106), (0, 0, 0))], .011, M_SKIN, ee, 1); lid.location = (-.022, 0, 0)
    bm = bmesh.new(); bm.from_mesh(lid.data); bmesh.ops.delete(bm, geom=[v for v in bm.verts if v.co.z < -.004], context='VERTS'); bm.to_mesh(lid.data); bm.free(); paint(lid, lambda c: [lerp(a, d, .22) for a, d in zip(FUR, CREAM)])
    hair(lid, 420, .016, 8, M_HAIR, (0, 0, -.6), rad=.0028)
    ls = Tube('lash', 16, 8, M_LASH, lid); ls.set(lambda q: V((.099*math.cos((q-.5)*2.3), .103*math.sin((q-.5)*2.3), -.004)), lambda x: .0095*math.sin(math.pi*min(.94, max(.06, x)))**.6); lids.append(lid)
ball('nose', (.034, .045, .032), M_NOSE, (.405, 0, .165), neck, 24)
for s in (1, -1): ball('tooth', (.013, .016, .028), M_TOOTH, (.36, s*.0155, .055), neck, 16, (0, .15, 0))
W_ = pbr('whisk', '#f4e6cf', .4)
for s in (1, -1):
    for k, (dy, dz) in enumerate([(.3, .1), (.34, .02), (.31, -.06)]):
        cu = bpy.data.curves.new('w', 'CURVE'); cu.dimensions = '3D'; cu.bevel_depth = .0022; sp = cu.splines.new('POLY'); sp.points.add(5)
        for q in range(6): t = q/5; sp.points[q].co = (.34-.1*t*t, s*(.06+dy*t), .12+dz*t-.05*t*t, 1); sp.points[q].radius = 1-.8*t
        o = link(bpy.data.objects.new('w', cu)); o.parent = neck; cu.materials.append(W_)
ears = []
for s in (1, -1):
    e = empty('ear', (-.02, s*.17, .375), neck); o = blob('earm', [((0, 0, .05), (.04, .088, .1), (0, 0, 0)), ((0, 0, .125), (.018, .034, .045), (0, 0, 0))], .012, M_SKIN, e, 3)
    paint(o, lambda c: [lerp(a, b, smooth(.0, .03, c.x)*.75) for a, b in zip([lerp(x, y, .5) for x, y in zip(FUR, DARKF)], lin('#e8b58c'))])
    tl = density(o, lambda c, n: lerp(.18, 1, smooth(.09, .155, c.z)), 'l'); hair(o, 1000, .14, 7, M_HAIR, (-.35, 0, 1.0), None, tl, brown=.05, clump=.5, norm=.45, rad=.0034)
    ears.append((e, s))
feet = [ball('foot', (.18, .075, .05), M_PAW, (.24, s*.21, .045), root, 24, (0, 0, s*.14)) for s in (1, -1)]
for f in feet:
    for k in (-1, 0, 1): ball('toe', (.055, .024, .024), M_PAW, (.16, k*.042, -.006), f, 14)
    paint(f, lambda c: FUR); f.data.materials.append(M_HAIR); fd = density(f, lambda c, n: 1 if n.z > -.1 and c.x < .1 else 0); hair(f, 500, .04, 8, M_HAIR, (.6, 0, -.1), fd, rad=.0032)
arms = []
for s in (1, -1):
    t = Tube('arm', 14, 14, M_SKIN, hipE); t.set(bez([(0, 0, 0), (.1, 0, 0), (.2, 0, 0)]), lambda x: .06); paint(t.o, lambda c: FUR)
    hair(t.o, 900, .06, 10, M_HAIR, (.1, 0, -.6), brown=.06, rad=.0034); h = empty('hand', (0, 0, 0), hipE); ball('palm', (.05, .04, .035), M_PAW, (0, 0, 0), h, 18)
    for k in (-1.5, -.5, .5, 1.5): ball('fing', (.036, .0125, .0125), M_PAW, (.05, k*.021, -.004*abs(k)), h, 12, (0, .35, k*.12))
    ball('thumb', (.028, .0125, .0125), M_PAW, (.015, -s*.042, .01), h, 12, (0, .2, -s*.9)); arms.append((t, h, s))
def arm(i, hand, elbow=(-.02, .1, -.16), rot=(0, 0, 0)):
    t, h, s = arms[i]; sh = V((.1, s*.17, .76)); hand = V(hand); el = (sh+hand)/2+V((elbow[0], s*elbow[1], elbow[2]))
    t.set(bez([sh, el, hand]), lambda x: lerp(.092, .05, smooth(0, .8, x)))
    h.location = hand; h.rotation_euler = rot
tail = Tube('tail', 46, 20, M_SKIN, root)
def tailset(phase, amp=1, lift=0):
    w = [math.sin(phase-i*.75)*amp for i in range(7)]
    pts = [(-.2, 0, .2), (-.46, .01, .17), (-.78, .02*w[1], .32), (-.9+.02*w[2], .03*w[2], .66), (-.72+.035*w[3], .05*w[3], .98+lift), (-.66+.06*w[4], .07*w[4], 1.26+lift), (-.9+.08*w[5], .08*w[5], 1.46+lift), (-1.16+.09*w[6], .09*w[6], 1.28+lift)]
    tail.set(catmull(pts), lambda x: lerp(.07, .19, smooth(0, .4, x))*lerp(1, .4, smooth(.78, 1, x)), 1.0)
tailset(0)
def tc(c): return FUR
paint(tail.o, tc)
a = tail.o.data.color_attributes['Col']
for lp in tail.o.data.loops:
    i, j = divmod(lp.vertex_index, 20); x = i/45; k = .5+.5*math.cos(2*math.pi*j/20)
    col = [lerp(p, q, .55*(1-x)) for p, q in zip(FUR, DARKF)]; col = [lerp(p, q, smooth(.35, 1, x)*.55) for p, q in zip(col, TIP)]; a.data[lp.index].color = (*col, 1)
g = tail.o.vertex_groups.new(name='l')
for v in tail.o.data.vertices: x = (v.index//20)/45; g.add([v.index], lerp(.3, 1, smooth(0, .4, x)), 'REPLACE')
hair(tail.o, 8000, .27, 14, M_TAIL, (-.12, 0, .22), None, 'l', brown=.16, clump=.35, rough=.03, norm=.8, rad=.0044); tail.o.particle_systems[0].settings.tangent_factor = .5*.27/4; tail.o.particle_systems[0].settings.tangent_phase = .0

# satchel: a strap fitted on the body and a small bag on the far hip
dg = C.evaluated_depsgraph_get()
def strap():
    c = V((.03, 0, .56)); pts = []
    for i in range(48):
        a = 2*math.pi*i/48; d = V((math.cos(a), math.sin(a)*.8, math.sin(a)*-.62)).normalized(); hit, loc, nn, _ = body.ray_cast(c, d)
        pts.append((loc if hit else c+d*.3)+d*.135)
    n = len(pts); bm = bmesh.new(); rows = []
    for i in range(n):
        tan = (pts[(i+1) % n]-pts[i-1]).normalized(); out = (pts[i]-c); out = (out-tan*out.dot(tan)).normalized(); wd = tan.cross(out).normalized()
        rows.append([bm.verts.new(pts[i]+wd*a+out*b) for a, b in ((-.036, -.008), (.036, -.008), (.036, .008), (-.036, .008))])
    for i in range(n):
        for k in range(4): bm.faces.new((rows[i][k], rows[(i+1) % n][k], rows[(i+1) % n][(k+1) % 4], rows[i][(k+1) % 4]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces); o = mesh_obj('strap', bm, M_LEATHER, hipE); q = o.modifiers.new('b', 'BEVEL'); q.width = .004; q.segments = 2; q.limit_method = 'ANGLE'
strap()
def rbox(name, size, m, loc, parent, rot=(0, 0, 0), bev=.03):
    bm = bmesh.new(); bmesh.ops.create_cube(bm, size=1); bmesh.ops.scale(bm, vec=size, verts=bm.verts); o = mesh_obj(name, bm, m, parent); o.location = loc; o.rotation_euler = rot
    k = o.modifiers.new('b', 'BEVEL'); k.width = bev; k.segments = 5; return o
bag = empty('bag', (-.06, -.47, .4), hipE); bag.rotation_euler = (.12, .1, -.12)
rbox('b1', (.32, .13, .27), M_LEATHER, (0, 0, 0), bag, bev=.045); rbox('b2', (.335, .15, .15), M_LEATHER, (0, -.004, .075), bag, bev=.045)
rbox('buckle', (.065, .024, .06), M_BRASS, (0, -.084, .01), bag, bev=.008)

# acorn
def acorn(name, sc=1, parent=None):
    e = empty(name, (0, 0, 0), parent); bm = bmesh.new(); bmesh.ops.create_uvsphere(bm, u_segments=36, v_segments=22, radius=1)
    for v in bm.verts: z = v.co.z; r = .115*(1-.12*max(0, -z)**2); v.co = (v.co.x*r, v.co.y*r, z*.145-(.02 if z < -.97 else 0))
    mesh_obj('nut', bm, M_NUT, e); bm = bmesh.new(); bmesh.ops.create_uvsphere(bm, u_segments=64, v_segments=34, radius=1); bmesh.ops.delete(bm, geom=[v for v in bm.verts if v.co.z < -.02], context='VERTS')
    for v in bm.verts:
        u = math.atan2(v.co.y, v.co.x); q = math.asin(max(-1, min(1, v.co.z))); k = .5+.5*math.cos(u*14+(round(q*9) % 2)*math.pi)*math.cos(q*28); r = 1+.045*k
        v.co = (v.co.x*.138*r, v.co.y*.138*r, .055+v.co.z*.085*r)
    o = mesh_obj('cap', bm, M_CAP, e); k = o.modifiers.new('s', 'SOLIDIFY'); k.thickness = .02
    ball('stem', (.014, .014, .045), M_STEM, (0, 0, .155), e, 12, (0, .25, 0)); e.scale = (sc,)*3; return e
nut = acorn('acorn')

# ground: a mossy island with grass, soil and a hole mound
def ground(R=1.34, cx=-.05, soil=None):
    bm = bmesh.new(); bmesh.ops.create_circle(bm, cap_ends=False, segments=96, radius=.02); rings = [bm.verts[:]]
    N = 34
    for i in range(1, N): rings.append([bm.verts.new((0, 0, 0)) for _ in range(96)])
    for i in range(N-1):
        for j in range(96): bm.faces.new((rings[i][j], rings[i][(j+1) % 96], rings[i+1][(j+1) % 96], rings[i+1][j]))
    bm.faces.new(rings[0][::-1])
    for i in range(N):
        for j in range(96):
            a = 2*math.pi*j/96; t = i/(N-1); r = R*t*(1+.05*noise.noise((math.cos(a)*2, math.sin(a)*2, 3))); x = cx+r*math.cos(a); y = r*math.sin(a)*.62
            z = .03*noise.noise((x*2.2, y*2.2, 0))-.02-.2*smooth(.78, 1, t)
            if soil: d = math.hypot(x-soil[0], y-soil[1]); z += soil[2]*math.exp(-(d/.27)**2)*(1+.4*noise.noise((x*9, y*9, 2)))+.02*smooth(.55, .1, d)*noise.noise((x*16, y*16, 5))
            rings[i][j].co = (x, y, z)
    o = mesh_obj('ground', bm, M_MOSS); o.data.materials.append(M_SOIL)
    for p in o.data.polygons:
        c = p.center; t = math.hypot(c.x-cx, c.y/.62)/R
        if t > .93 or soil and math.hypot(c.x-soil[0], c.y-soil[1]) < .42+.1*noise.noise((c.x*5, c.y*5, 1)): p.material_index = 1
    def gd(c, n):
        t = math.hypot(c.x-cx, c.y/.62)/R; s = 1-smooth(.86, .96, t)
        if soil: s *= smooth(.36, .56, math.hypot(c.x-soil[0], c.y-soil[1]))
        return s*(1 if math.hypot(c.x-.0, c.y) > .42 else .25)*(.45+.9*max(0, noise.noise((c.x*2.6, c.y*2.6, 7))+.35))
    d = density(o, gd); hair(o, 2100, .17, 6, M_GRASS, (.15, 0, .9), d, brown=.3, clump=.1, norm=.35, rad=.0095, rough=.03, tip=.1, seed=4)
    return o
TAU_ = 2*math.pi
def leafmesh(name, L, Wd, m, parent=None):
    bm = bmesh.new(); n = 10; rows = []
    for i in range(n+1):
        t = i/n; w = Wd*math.sin(math.pi*min(1, t*.96+.02))**.8*(1-.25*t); z = .18*L*math.sin(t*math.pi*.9); rows.append([bm.verts.new((L*t, w*q, z+abs(q)*w*.35)) for q in (-1, -.5, 0, .5, 1)])
    for i in range(n):
        for j in range(4): bm.faces.new((rows[i][j], rows[i+1][j], rows[i+1][j+1], rows[i][j+1]))
    return mesh_obj(name, bm, m, parent)

HERO = STATE.startswith(('hero', 'pan')); NIGHT = STATE.endswith('night')
if HERO:
    MIST = lin('#1d3a58') if NIGHT else lin('#93a655'); rnd = random.Random(11)
    def misty(col, d): return [lerp(a, b, min(.93, max(0, (d-1)/11))**.8) for a, b in zip(lin(col), MIST)]
    def hexof(c): return '#'+''.join('%02x' % round(255*(12.92*x if x <= .0031308 else 1.055*x**(1/2.4)-.055)) for x in c)
    bm = bmesh.new(); bmesh.ops.create_grid(bm, x_segments=150, y_segments=110, size=1)
    def gz(x, y): return .16*noise.noise((x*.55, y*.55, 1))+.05*noise.noise((x*2, y*2, 4))-.06+.05*max(0, y-1)-.1*math.exp(-((x-.35*math.sin(y*.7)-1.5)/.6)**2)
    for v in bm.verts: x, y = v.co.x*8.5, v.co.y*7+3.6; v.co = (x, y, gz(x, y))
    g = mesh_obj('field', bm, pbr('field', hexof(misty('#4a6424' if not NIGHT else '#2c4426', 1)), .95, bump=.8, scale=9, var=.4))
    def fd(c, n): return max(0, 1-max(0, c.y-1)/6)**1.5*(.35+.9*max(0, noise.noise((c.x*1.2, c.y*1.2, 7))+.4))*smooth(.35, .75, abs(c.x-.35*math.sin(c.y*.7)-1.5))
    d = density(g, fd); hair(g, 15000, .3, 8, hairmat('ngrass', 1.6, .4, '#33562c') if NIGHT else M_GRASS, (.2, -.05, .9), d, brown=.35, clump=.15, norm=.3, rad=.012, rough=.05, tip=.08, seed=4)
    def tree(x, y, R, lean=0, col='#5b4129'):
        k = Tube('trunk', 30, 40, pbr('bark', hexof(misty(col, y)), .9, bump=1 if y < 5 else .4, scale=6, var=.4 if y < 5 else .1), None); z0 = gz(x, y)-.2
        k.set(lambda q: V((x+lean*q*q*6+.08*math.sin(q*5+x), y, z0+q*7.5)), lambda q: R*(1+1.3*math.exp(-q*16)-.25*q))
        if y < 6:
            co = [c for v in k.o.data.vertices for c in v.co]
            for i, v in enumerate(k.o.data.vertices): q = (i//40)/29; a = (i % 40)/40*TAU_; w = 1+.13*math.cos(a*7+x)*(1+2*math.exp(-q*18))*.6+.05*math.cos(a*17+q*9); c = V((x+lean*q*q*6, y, v.co.z)); v.co = c+(v.co-c)*w
    for x, y, R, l in [(-3.3, 2.2, .52, .1), (3.7, 3., .6, -.1), (-1.9, 5.6, .42, .06), (1.9, 6.4, .46, .0), (-5, 5, .6, 0), (5.6, 6, .5, 0), (-.7, 8.4, .4, .03), (3.6, 8.6, .4, 0), (-3.6, 8.2, .42, 0), (.9, 9.6, .34, 0), (-2.2, 10, .3, 0), (2.6, 10.2, .3, 0), (-6.6, 8, .5, 0), (7, 9, .5, 0), (-1.4, 11, .24, .02), (.1, 11.4, .22, 0), (1.7, 11, .26, 0), (3.4, 11.5, .24, 0), (-4.4, 11, .28, 0), (-5.6, 11.5, .25, 0), (5., 11, .28, 0), (6.2, 11.6, .26, 0), (-2.9, 11.8, .2, 0)]: tree(x, y, R, l)
    base = leafmesh('lf', .17, .055, None)
    def bush(x, y, R, n, col, zf=.8):
        m = pbr('bl', hexof(misty(col, y)), .5, sss=.25, var=.25, scale=5)
        me = base.data.copy(); me.materials.append(m)
        for _ in range(n):
            u_ = V((rnd.gauss(0, 1), rnd.gauss(0, 1), abs(rnd.gauss(0, 1)))).normalized(); p = V((x, y, gz(x, y)))+V((u_.x*R*1.25, u_.y*R, u_.z*R*zf))*rnd.uniform(.55, 1.05); o = link(bpy.data.objects.new('l', me)); o.location = p
            o.rotation_euler = (V((u_.x, u_.y, u_.z+.25))+V([rnd.uniform(-.5, .5) for _ in range(3)])).to_track_quat('X', 'Z').to_euler(); o.scale = (rnd.uniform(.8, 1.5),)*3
    bush(-2.6, 1.1, .75, 520, '#4f7d2c'); bush(3.1, 1.6, .85, 600, '#3f6d2a'); bush(-4.6, 3.2, 1.1, 420, '#5d8a35'); bush(1.2, 5, .8, 260, '#6f9a3f'); bush(-1., 6.6, .9, 240, '#83a84a'); bush(4.6, 4.6, 1.1, 320, '#587f34')
    for k in range(9): bush(-7+k*1.8+rnd.uniform(-.4, .4), 8.8+rnd.uniform(-.5, .8), rnd.uniform(.8, 1.3), 120, '#5f8a38')
    for x, y, s in [(-1.32, -.5, 1), (-1.56, -.28, .72), (-1.14, -.16, .55), (1.72, -.3, .9), (1.93, -.05, .6)]:
        z = gz(x, y); st = Tube('ms', 10, 16, pbr('stalk', '#f0e2c8', .6, sss=.3, bump=.1), None); st.set(bez([(x, y, z-.03), (x+.02*s, y, z+.12*s), (x-.01, y, z+.24*s)]), lambda q: s*lerp(.05, .032, q))
        cp = ball('mc', (.15*s, .15*s, .1*s), pbr('mcap', '#c2452a', .35, coat=.5, sss=.2, var=.12), (x, y, z+.225*s), None, 32)
        for v in cp.data.vertices: v.co.z = max(v.co.z, -.012*s)
        for q in range(9): a = q*2.4; h = .25+.6*(q/9); k = math.sqrt(1-h*h); ball('dot', (.017*s, .017*s, .009*s), pbr('dot', '#fff3dc', .7), (x+.148*s*k*math.cos(a), y+.148*s*k*math.sin(a), z+.225*s+.1*s*h), None, 10)
    if STATE.startswith('hero'):  # the stump that the squirrel stands on
        z0 = gz(0, 0); st = Tube('stump', 12, 56, pbr('sb', '#6a4a2c', .9, bump=1, scale=9, var=.4), None); st.set(lambda q: V((-.05, 0, z0-.25+q*.75)), lambda q: .78*(1+.55*math.exp(-q*4.5)))
        for i, v in enumerate(st.o.data.vertices): q = (i//56)/11; a = (i % 56)/56*TAU_; w = 1+.09*math.cos(a*6)*(1.2-q)+.03*math.cos(a*19); v.co = (-.05+(v.co.x+.05)*w, v.co.y*w*.82, v.co.z)
        top = z0+.5; tm, n, l = mat('rings'); wv = n.new('ShaderNodeTexWave'); wv.wave_type = 'RINGS'; wv.rings_direction = 'Z'; wv.inputs['Scale'].default_value = 5; wv.inputs['Distortion'].default_value = 1.6; wv.inputs['Detail'].default_value = 3; c_ = n.new('ShaderNodeTexCoord'); l.new(c_.outputs['Object'], wv.inputs['Vector'])
        rr = n.new('ShaderNodeValToRGB'); rr.color_ramp.elements[0].color = (*lin('#a87843'), 1); rr.color_ramp.elements[1].color = (*lin('#d9b076'), 1); l.new(wv.outputs['Fac'], rr.inputs['Fac']); l.new(rr.outputs['Color'], n['Principled BSDF'].inputs['Base Color']); n['Principled BSDF'].inputs['Roughness'].default_value = .7
        bm = bmesh.new(); bmesh.ops.create_circle(bm, cap_ends=True, segments=72, radius=.77); [setattr(v, 'co', V((v.co.x, v.co.y*.82, 0))) for v in bm.verts]; o = mesh_obj('top', bm, tm, None, False); o.location = (-.05, 0, top+.004)
        ms = blob('moss', [((-.55, -.38, top-.05), (.22, .16, .12), (0, 0, .5)), ((-.3, -.56, top-.16), (.2, .1, .14), (0, 0, 0)), ((.5, -.42, top-.12), (.2, .13, .13), (0, 0, -.4)), ((-.72, 0, top-.12), (.12, .22, .15), (0, 0, 0))], .03, M_MOSS, None, 4); hair(ms, 1500, .05, 6, M_GRASS, (0, 0, .4), brown=.3, rad=.005, seed=8)
        SQZ = top
    # leaves that frame the top of the picture, close to the lens
    lm = base.data.copy(); lm.materials.append(pbr('cl', '#24491f' if not NIGHT else '#12283a', .5, sss=.2, var=.3, scale=5)); hz = 3.35 if STATE.startswith('hero') else 2.75
    for _ in range(1500):
        x = rnd.uniform(-3.6, 3.6); y = rnd.uniform(-1.6, .6); edge = .34+.75*(abs(x)/3.6)**1.6+.25*noise.noise((x*1.3, 3, 1)); o = link(bpy.data.objects.new('l', lm)); o.location = (x, y, hz-rnd.random()**1.6*edge*1.5+.2); o.rotation_euler = (rnd.uniform(-.6, .6), rnd.uniform(.4, 1.6), rnd.uniform(0, 6.3)); o.scale = (rnd.uniform(1.2, 2.2),)*3
SOIL = {'burying': (.74, -.33, .1), 'stashed': (.74, -.33, .19)}.get(STATE)
gr = None if HERO else ground(soil=SOIL)
random.seed(5)
for k in range(0 if HERO else 9):  # little stones and fallen leaves
    a = random.uniform(0, 6.28); r = random.uniform(.85, 1.15); s = random.uniform(.03, .075)
    ball('stone', (s*1.3, s, s*.7), pbr('st%d' % k, random.choice(['#8d8678', '#a39a88', '#6f6a60']), .8, bump=.6, scale=20), (-.1+r*math.cos(a), r*math.sin(a)*.58, .0), None, 14, (random.random(), random.random(), random.random()*3))
ML = [pbr('fall%d' % i, c, .55, sss=.2, bump=.2, var=.2, scale=12) for i, c in enumerate(['#c8692a', '#d99a35', '#a8431f'])]
for k, (x, y) in enumerate([] if HERO else [(-.95, -.4), (.35, -.68), (1.05, .25), (-.4, -.7)]):
    o = leafmesh('fl', .2, .065, ML[k % 3]); o.location = (x, y, .035); o.rotation_euler = (.25, .1, k*1.9)
clods = []
if STATE == 'burying':
    for k in range(16): bm = bmesh.new(); bmesh.ops.create_icosphere(bm, subdivisions=2, radius=random.uniform(.018, .045)); [setattr(v, 'co', v.co*(1+.35*noise.noise(v.co*40+V((k, 0, 0))))) for v in bm.verts]; clods.append((mesh_obj('clod', bm, M_CLOD), k/16, random.uniform(-.5, .5), random.uniform(.7, 1.2)))
sprout = None
if STATE == 'stashed':
    sprout = empty('sprout', (SOIL[0], SOIL[1], .15)); sprout.rotation_euler = (0, 0, .5); st = Tube('sst', 8, 8, M_LEAF, sprout); st.set(bez([(0, 0, 0), (.01, 0, .12), (-.02, 0, .24)]), lambda x: .013); lv = []
    for s in (1, -1): p = empty('lp', (-.02, 0, .235), sprout); leafmesh('sl', .2, .062, M_LEAF, p); p.rotation_euler = (0, -.45, -.5 if s > 0 else 2.6); lv.append(p)

# ---------- light, camera, render
def area(name, loc, size, power, col, target=(0, 0, .8)):
    l = bpy.data.lights.new(name, 'AREA'); l.size = size; l.energy = power; l.color = col; o = link(bpy.data.objects.new(name, l)); o.location = loc; o.rotation_euler = (V(target)-V(loc)).to_track_quat('-Z', 'Y').to_euler(); return o
area('key', (-2.4, -3.2, 4.2), 1.7, 300, (1, .87, .68)); area('rim', (2.6, 3.4, 3.4), 1.4, 380, (1, .78, .48)); area('rim2', (-3.4, 2.6, 2.6), 1.6, 170, (.75, .95, .7)); area('fill', (3.4, -3.6, 1.6), 3.4, 70, (.72, .86, 1))
if HERO:
    for o in [o for o in S.objects if o.type == 'LIGHT']: bpy.data.objects.remove(o)
    if NIGHT:
        area('moon', (-3.4, 5, 7), 1.6, 900, (.5, .68, 1)); area('moonf', (-3.6, -5, 3.6), 2.4, 330, (.5, .66, 1), (0, 0, 1.4)); L = bpy.data.lights.new('lamp', 'POINT'); L.energy = 40; L.color = (1, .6, .24); L.shadow_soft_size = .07; lo = link(bpy.data.objects.new('lamp', L)); lo.location = (.6, -.46, SQZ+.17 if STATE.startswith('hero') else 1)
        if STATE.startswith('hero'):
            gm = pbr('glow', '#ffb14a', .4); gm.node_tree.nodes['Principled BSDF'].inputs['Emission Color'].default_value = (1, .5, .13, 1); gm.node_tree.nodes['Principled BSDF'].inputs['Emission Strength'].default_value = 16
            X, Y, Z = .6, -.46, SQZ; lo.visible_camera = False; L.shadow_soft_size = .05; L.use_shadow = True
            fl = ball('flame', (.034, .034, .058), gm, (X, Y, Z+.15), None, 16); fl.visible_shadow = False
            for z, rr, h in ((.02, .1, .02), (.27, .105, .018), (.3, .07, .03)): ball('lp', (rr, rr, h), M_BRASS, (X, Y, Z+z), None, 28)
            for k in range(4): a = k*math.pi/2+.4; u = Tube('post', 4, 8, M_BRASS, None); u.set(bez([(X+.085*math.cos(a), Y+.085*math.sin(a), Z+.02), (X+.1*math.cos(a), Y+.1*math.sin(a), Z+.14), (X+.085*math.cos(a), Y+.085*math.sin(a), Z+.27)]), lambda q: .0085)
            u = Tube('ring', 16, 8, M_BRASS, None); u.set(lambda q: V((X+.05*math.cos(TAU_*q), Y, Z+.375+.05*math.sin(TAU_*q))), lambda q: .007)
    else:
        area('sun', (3.6, 5.5, 6.5), 1., 1900, (1, .76, .38)); area('key', (-3.4, -4.4, 5), 1.5, 330, (1, .85, .62)); area('sky', (3.6, -4, 3), 4, 60, (.6, .85, 1)); area('pool', (-1.5, 6.5, 8), .8, 1500, (1, .85, .45), (.8, 3.6, 0)); area('pool2', (6, 8, 8), .8, 900, (1, .85, .45), (-2.4, 3, 0))
w = bpy.data.worlds.new('w'); S.world = w; w.use_nodes = True; w.node_tree.nodes['Background'].inputs[0].default_value = (.42, .5, .46, 1); w.node_tree.nodes['Background'].inputs[1].default_value = .42
cam = bpy.data.cameras.new('c'); co = link(bpy.data.objects.new('c', cam)); S.camera = co; cam.lens = 70; cx = -.1; co.location = (cx+.2, -8.3, 2.2); co.rotation_euler = (V((cx-.05, 0, .83))-V(co.location)).to_track_quat('-Z', 'Y').to_euler()
cam.sensor_width = 36; cam.sensor_fit = 'HORIZONTAL'; cam.lens = 36*8.4/3.02
if HERO:
    m, n, l = mat('backdrop'); n.remove(n['Principled BSDF']); em = n.new('ShaderNodeEmission'); tc_ = n.new('ShaderNodeTexCoord'); mp = n.new('ShaderNodeMapping'); mp.inputs['Location'].default_value = (-1.5, -1.0, 0); mp.inputs['Scale'].default_value = (3., 2.9, 1); gr_ = n.new('ShaderNodeTexGradient'); gr_.gradient_type = 'SPHERICAL'; rp = n.new('ShaderNodeValToRGB')
    l.new(tc_.outputs['UV'], mp.inputs[0]); l.new(mp.outputs[0], gr_.inputs[0]); l.new(gr_.outputs['Fac'], rp.inputs[0]); l.new(rp.outputs[0], em.inputs[0]); l.new(em.outputs[0], n['Material Output'].inputs[0])
    st_ = [(0, '#07121f'), (.45, '#14304a'), (.95, '#5f93bb')] if NIGHT else [(0, '#1f3f22'), (.38, '#4f7a35'), (.7, '#c9bd55'), (1, '#ffeaa0')]
    e_ = rp.color_ramp.elements; e_[0].position, e_[0].color = st_[0][0], (*lin(st_[0][1]), 1); e_[1].position, e_[1].color = st_[-1][0], (*lin(st_[-1][1]), 1)
    for p_, c_ in st_[1:-1]: q_ = e_.new(p_); q_.color = (*lin(c_), 1)
    em.inputs[1].default_value = .8 if NIGHT else 1.15
    bpy.ops.mesh.primitive_plane_add(size=1); bd = C.object; bd.scale = (30, 15, 1); bd.location = (0, 13, 5); bd.rotation_euler = (math.pi/2, 0, 0); bd.data.materials.append(m)
    if STATE.startswith('hero'): co.location = (.1, -7.2, 2.0); co.rotation_euler = (V((.05, 0, 1.28))-V(co.location)).to_track_quat('-Z', 'Y').to_euler(); cam.lens = 52 if W > H else 79
    else: co.location = (0, -6.4, 1.5); co.rotation_euler = (V((0, 0, 1.0))-V(co.location)).to_track_quat('-Z', 'Y').to_euler(); cam.lens = 34
    cam.dof.use_dof = True; cam.dof.focus_distance = 7.0; cam.dof.aperture_fstop = .55
    w.node_tree.nodes['Background'].inputs[0].default_value = (.05, .1, .22, 1) if NIGHT else (.36, .5, .3, 1); w.node_tree.nodes['Background'].inputs[1].default_value = .3
S.render.engine = 'CYCLES'; cy = S.cycles; cy.device = 'CPU'; cy.samples = SPP; cy.use_adaptive_sampling = True; cy.adaptive_threshold = .02; cy.max_bounces = 7; cy.transparent_max_bounces = 16
try: cy.use_denoising = True; cy.denoiser = 'OPENIMAGEDENOISE'
except Exception as e: print('NODENOISE', e); cy.use_denoising = False
S.render.film_transparent = not HERO; S.render.resolution_x, S.render.resolution_y = W, H; S.render.image_settings.file_format = 'PNG'; S.render.image_settings.color_mode = 'RGBA'
S.cycles_curves.shape = 'RIBBONS'; S.view_settings.view_transform = 'AgX'; S.view_settings.look = 'AgX - Medium High Contrast'; S.view_settings.exposure = .55 if not HERO else (.75 if NIGHT else .3)
S.render.threads_mode = 'FIXED'; S.render.threads = int(os.environ.get('THREADS', '14')); S.render.use_persistent_data = False

# ---------- poses: u runs 0..1 over the clip
TAU = 2*math.pi
def blink(u, at, w=.045): return max(0, 1-abs(u-at)/w)
def pose(u):
    if HERO:
        if STATE.startswith('pan'): root.location = (0, -40, 0); nut.location = (0, -40, 0); return
        root.location = (0, 0, SQZ-.0); root.rotation_euler = (0, 0, -.92); neck.rotation_euler = (.06, -.02, -.1); tailset(.8)
        nut.parent = hipE; nut.location = (.43, 0, .53); nut.rotation_euler = (0, .22, 0); nut.scale = (1.18,)*3; arm(0, (.4, .13, .5), (.02, .09, -.1), (0, -.2, -1.1)); arm(1, (.4, -.13, .5), (.02, .09, -.1), (0, -.2, 1.1))
        for l in lids: l.rotation_euler = (0, -1.25, 0)
        for e, s in ears: e.rotation_euler = (-s*.24, -.12, s*.35)
        return
    root.rotation_euler = (0, 0, -.8); hipE.rotation_euler = (0, 0, 0); hipE.scale = (1, 1, 1); neck.rotation_euler = (0, 0, 0); nut.parent = hipE; b = 0; ew = 0
    turn = {'burying': -.45, 'stashed': -.45}.get(STATE, -.8); root.rotation_euler = (0, 0, turn)
    if STATE == 'holding':
        br = math.sin(TAU*u*1); hipE.scale = (1+.012*br, 1+.012*br, 1+.016*br); hipE.rotation_euler = (0, .02*math.sin(TAU*u), 0)
        neck.rotation_euler = (.05*math.sin(TAU*u), .05+.03*math.sin(TAU*u+.8), -.14+.05*math.sin(TAU*u+2)); tailset(TAU*u); b = max(blink(u, .3), blink(u, .42)); ew = blink(u, .7, .06)*.5
        nut.location = (.43, 0, .53+.006*br); nut.rotation_euler = (0, .22, 0); nut.scale = (1.18,)*3; arm(0, (.4, .13, .5), (.02, .09, -.1), (0, -.2, -1.1)); arm(1, (.4, -.13, .5), (.02, .09, -.1), (0, -.2, 1.1))
    elif STATE == 'burying':
        k = TAU*u*2; dig = math.sin(k); a = .62+.05*math.cos(k*2); hipE.rotation_euler = (.05*dig, a, .06*dig); hipE.scale = (1, 1, 1+.025*math.cos(k*2)); neck.rotation_euler = (.07*dig, -.22-.06*math.cos(k*2), -.34); tailset(TAU*u, 1.6, -.04)
        b = blink(u, .8, .05); ew = .14*dig
        for i, s in ((0, 1), (1, -1)):
            q = k+(0 if i == 0 else math.pi); X = .78+.15*math.cos(q); Z = .0+.17*max(-.25, math.sin(q)); arm(i, (X*math.cos(a)-Z*math.sin(a), s*.1, X*math.sin(a)+Z*math.cos(a)), (.02, .07, -.03), (0, .9-.8*math.sin(q), 0))
        nut.parent = None; nut.location = (1.13, -.12, .12); nut.rotation_euler = (.1, .38, .5); nut.scale = (1.05,)*3
        for o, ph, side, sp in clods:
            t = (u*2+ph) % 1; o.location = (.72-1.25*t*sp*.55, -.3+(side-.15)*t*.8, .1+1.7*sp*t-2.2*t*t); o.scale = ((1 if .02 < t < .82 else 0),)*3; o.rotation_euler = (t*7, t*9+ph, 0)
    elif STATE == 'stashed':
        lean = smooth(0, .12, u)*(1-smooth(.5, .66, u)); pat = math.sin(TAU*u*7)*smooth(.06, .14, u)*(1-smooth(.4, .48, u)); joy = smooth(.6, .72, u); hop = math.sin(math.pi*max(0, min(1, (u-.6)/.17)))
        root.location = (0, 0, .13*hop); sq = -.09*math.sin(math.pi*max(0, min(1, (u-.76)/.12))); hipE.scale = (1-sq*.6, 1-sq*.6, 1+sq+.04*hop); hipE.rotation_euler = (0, .5*lean, 0); neck.rotation_euler = (.1*joy, -.16*lean-.1*joy, -.3-.16*joy); tailset(TAU*u*1.5, 1+.6*joy); b = joy
        for i, s in ((0, 1), (1, -1)):
            down = V((.6, s*.12, .47+(.075 if i == 0 else -.075)*pat)); up = V((.36, s*.16, .62)); arm(i, down.lerp(up, 1-lean if u > .3 else 1-lean), (.05, .09, -.06), (0, lerp(-.5, .5, lean), -s*.9*(1-lean)))
        nut.scale = (.0001,)*3; g_ = smooth(.5, .7, u); ov = 1+.18*math.sin(max(0, u-.66)*26)*math.exp(-max(0, u-.66)*14); sprout.scale = (max(.001, g_*ov),)*3
        for p, s in zip(lv, (1, -1)): p.rotation_euler = (0, lerp(-1.35, -.4, smooth(.58, .8, u))+.05*math.sin(TAU*u*2), -.5 if s > 0 else 2.6)
    elif STATE == 'stuck':
        k = math.sin(TAU*u*3)*smooth(.1, .2, u)*(1-smooth(.75, .85, u)); hipE.rotation_euler = (0, -.03, 0); neck.rotation_euler = (-.2+.03*math.sin(TAU*u), .05, -.12); tailset(TAU*u, .7, -.06); b = max(blink(u, .5), blink(u, .92)); ew = .1
        arm(1, (.1, -.37, 1.27+.04*k), (.0, .16, -.05), (.3, -1.5, .5)); arm(0, (.35, .13, .5), (.03, .08, -.1), (0, .1, -.7))
        nut.parent = None; nut.location = (.95, -.42, .115); nut.rotation_euler = (1.45, .2, .5+.03*math.sin(TAU*u)); nut.scale = (1.05,)*3
    for l in lids: l.rotation_euler = (0, lerp(-1.25, .62 if STATE != 'stashed' else .8, b), 0)
    for e, s in ears: e.rotation_euler = (-s*(.24+ew*.6), -.12-ew*.5, s*.35)
pose(0)
N, sel = (0, None) if WHICH.startswith('single') else (int(WHICH.split('@')[0]), WHICH.split('@')[1] if '@' in WHICH else None)
os.makedirs(OUT, exist_ok=True)
fr = [WHICH.split(':')[1:]] if WHICH.startswith('single') else None
if fr: us = [float(x) for x in WHICH.split(':')[1].split(',')]; jobs = [(i, u) for i, u in enumerate(us)]
else: a_, b_ = (map(int, sel.split('-')) if sel else (0, N-1)); D = N if STATE != 'stashed' else N-1; jobs = [(i, i/D) for i in range(a_, b_+1)]
for i, u in jobs:
    pose(u); C.view_layer.update(); S.render.filepath = f'{OUT}/{STATE}-{i:03d}.png'; bpy.ops.render.render(write_still=True); print('DONE', i, flush=True)
