// Runoff flux organization follows the MIT-licensed UnityTerrainErosionGPU reference; see Third Party Notices.md.
// Six finite strata, bottom to top; deposited sand covers deposited mud in the final two strata. RGBA: 0, sand, gravel, mud BULK thickness (metres).
// Suspension uses SOLID volume per area. Runoff can weather rock into sediment; marine keeps rock fixed.
// Preserve arithmetic order for iterated height and inventory updates. Reassociation of
// trace deposits can otherwise change which stratum is exposed on subsequent steps.
Texture2DArray<float4> BedIn;
RWTexture2DArray<float4> BedOut;
Texture2D<float4> SuspendedIn;
RWTexture2D<float4> SuspendedOut;
Texture2D<float4> WaterIn;
RWTexture2D<float4> WaterOut;
Texture2D<float> Bedrock;
Texture2D<float> OriginalBedrock;
RWTexture2D<float> BedrockOut;
Texture2DArray<float4> BedFlux;
RWTexture2DArray<float4> BedFluxOut;
Texture2DArray<float4> SuspensionFlux;
RWTexture2DArray<float4> SuspensionFluxOut;
Texture2D<float4> WaterFlux;
RWTexture2D<float4> WaterFluxOut;
RWTexture2D<float> LimitCount;
Texture2D<float4> ExportedIn;
RWTexture2D<float4> ExportedOut;
int _Resolution, _Runoff;
float _CellSize, _DomainSize, _DeltaTime, _RunoffRate;
float _MudErosionStress, _MudDepositionStress, _MudErosionRate;
float _MaximumRockErosion, _CoatingDepth, _MudCoatingDepth, _SandCoatingDepth;
float _ActiveLayerDepth;
float _MarineShelterDistance, _MarineShelterRelief, _MarineMaximumSpeedFactor;
float3 _MarineReposeSlopes;
float3 _WeatheredRockFractions;
float3 _GrainSizes, _CriticalShields, _Settling;
float4 _Current;
#define BED_LAYER_COUNT 6
static const float SolidFraction = 0.6;
static const float RelativeDensity = 2650.0 / 1025.0 - 1.0;
static const float Gravity = 9.81;
static const int2 Directions[4] = {int2(1,0),int2(0,1),int2(-1,0),int2(0,-1)};

bool Inside(int2 p) { return all(p >= 0) && all(p < _Resolution); }
precise float Sum(precise float3 v) { return v.x + v.y + v.z; }
precise float Height(int2 p)
{
    precise float result = Bedrock[p];
    for(int layer=0;layer<BED_LAYER_COUNT;layer++) result += Sum(BedIn[int3(p,layer)].gba);
    return result;
}
int Exposed(int2 p)
{
    int result=-1;
    [unroll] for(int layer=0;layer<BED_LAYER_COUNT;layer++)
        if(Sum(BedIn[int3(p,layer)].gba)>0)result=layer;
    return result;
}
precise float3 GranularSupplyAt(int2 p)
{
    precise float3 supply=0;
    // Trace deposits do not seal the older bed; thick cover still shields deeper strata.
    precise float depth=_ActiveLayerDepth;
    for(int layer=3;layer>=0;layer--)
    {
        precise float3 bed=BedIn[int3(p,layer)].gba;
        precise float thickness=Sum(bed);
        if(thickness>0 && depth>0)
        {
            precise float take=min(depth,thickness);
            if(take==thickness)supply+=bed;
            else supply+=bed*(take/thickness);
            depth=max(0,depth-take);
        }
    }
    return supply;
}
precise float3 SupplyAt(int2 p)
{
    precise float3 supply=0;
    if(_Runoff!=0)
    {
        int top=Exposed(p);
        if(top>=0)supply=BedIn[int3(p,top)].gba;
    }
    else
    {
        precise float coating=BedIn[int3(p,4)].a;
        supply=GranularSupplyAt(p)*exp(-coating/_MudCoatingDepth);
        supply.z+=min(coating,_ActiveLayerDepth);
        precise float sand=BedIn[int3(p,5)].g;
        supply*=exp(-sand/_SandCoatingDepth);
        supply.x+=min(sand,_ActiveLayerDepth);
    }
    return supply;
}
precise float3 SurfaceFractionsAt(int2 p,precise float3 available)
{
    if(_Runoff!=0)return available/max(Sum(available),0.0000001);
    precise float3 surface=GranularSupplyAt(p);
    surface/=max(Sum(surface),0.0000001);
    precise float cover=0;
    [unroll] for(int layer=0;layer<4;layer++)cover+=Sum(BedIn[int3(p,layer)].gba);
    surface*=1-exp(-cover/_CoatingDepth);
    precise float opacity=1-exp(-BedIn[int3(p,4)].a/_MudCoatingDepth);
    surface=surface*(1-opacity)+float3(0,0,opacity);
    precise float sandOpacity=1-exp(-BedIn[int3(p,5)].g/_SandCoatingDepth);
    surface=surface*(1-sandOpacity)+float3(sandOpacity,0,0);
    return surface/max(Sum(surface),0.0000001);
}
void RemoveSupply(inout precise float3 beds[BED_LAYER_COUNT],precise float3 amount)
{
    [unroll]
    for(int layer=BED_LAYER_COUNT-1;layer>=0;layer--)
    {
        precise float3 removed=min(beds[layer],amount);
        beds[layer]-=removed;
        amount=max(0,amount-removed);
    }
}
void DepositGranular(inout precise float3 beds[BED_LAYER_COUNT],precise float2 amount)
{
    // Authoring order: finite deposited sand always covers deposited mud.
    // Gravel incorporates older mud into the active mixture beneath the sand cover.
    precise float buried=beds[4].z*(1-exp(-amount.y/_MudCoatingDepth));
    beds[4].z-=buried;
    beds[3]+=float3(0,amount.y,buried);
    beds[5].x+=amount.x;
}
// Maintain an actual finite active layer rather than repeatedly averaging a static
// column. Fine grains can leave while immobile gravel accumulates at the surface.
// Excess surface mixture is buried in stratum 2; erosion recruits the upper substrate.
void BalanceActiveLayer(inout precise float3 beds[BED_LAYER_COUNT])
{
    precise float total=Sum(beds[3]);
    if(total>_ActiveLayerDepth)
    {
        precise float3 buried=beds[3]*((total-_ActiveLayerDepth)/total);
        beds[3]-=buried;
        beds[2]+=buried;
    }
    precise float remaining=max(0,_ActiveLayerDepth-Sum(beds[3]));
    [unroll] for(int layer=2;layer>=0;layer--)
    {
        precise float thickness=Sum(beds[layer]);
        if(thickness>0 && remaining>0)
        {
            precise float take=min(remaining,thickness);
            precise float3 recruited=beds[layer];
            // Copy a completely recruited layer directly. Dividing subnormal traces
            // can overflow the GPU reciprocal even when the intended ratio is one.
            if(take<thickness)recruited*=take/thickness;
            beds[layer]-=recruited;
            beds[3]+=recruited;
            remaining=max(0,remaining-take);
        }
    }
}
precise float Activity(int2 p)
{
    precise float2 world = p*_CellSize-_DomainSize*0.5;
    return smoothstep(0.0,32.0,_DomainSize*0.5-max(abs(world.x),abs(world.y)));
}
precise float WetDepth(int2 p)
{
    precise float depth=WaterIn[p].r;
    if(_Runoff==0)depth=max(0,-Height(p));
    return depth;
}
precise float2 Velocity(int2 p)
{
    precise float2 velocity=WaterIn[p].gb;
    if(_Runoff==0)
    {
        velocity=0;
        precise float speed=length(_Current.xy);
        if(WetDepth(p)>=0.05 && speed>0)
        {
            precise float2 direction=_Current.xy/speed;
            int2 upstream=clamp(p-int2(round(direction*_MarineShelterDistance/_CellSize)),0,_Resolution-1);
            precise float rise=Height(p)-Height(upstream);
            // Explicit terrain-authoring approximation: faster flow over the upstream
            // face and shelter below an upstream rise. This is not a solved flow field.
            precise float factor=1+min(_MarineMaximumSpeedFactor-1,max(0,rise)/_MarineShelterRelief);
            if(rise<0)factor=exp(rise/_MarineShelterRelief);
            velocity=_Current.xy*factor*Activity(p);
        }
    }
    return velocity;
}
precise float Stress(int2 p)
{
    precise float h=WetDepth(p);
    if(h<=0.00001) return 0;
    int top=Exposed(p);
    precise float grain=_GrainSizes.x;
    if(top>=0)
    {
        precise float3 fractions=SurfaceFractionsAt(p,SupplyAt(p));
        grain=dot(fractions,_GrainSizes);
    }
    precise float roughness=max(grain/12.0,0.00001);
    precise float drag=pow(0.4/(log(max(h,10*roughness)/roughness)-1),2);
    precise float2 velocity=Velocity(p);
    return 1025.0*drag*dot(velocity,velocity);
}

[numthreads(8,8,1)]
void AddRunoff(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float4 water=WaterIn[p];
    water.r+=_RunoffRate*_DeltaTime;
    WaterOut[p]=water;
}

precise float RunoffDirection(int2 p,int2 offset,precise float previousFlux)
{
    int2 neighbour=p+offset;
    precise float h=WaterIn[p].r;
    precise float neighbourHead;
    if(Inside(neighbour))neighbourHead=Height(neighbour)+WaterIn[neighbour].r;
    else neighbourHead=2*Height(p)-Height(p-offset);
    precise float difference=Height(p)+h-neighbourHead;
    return max(0,previousFlux+_DeltaTime*Gravity*h*difference);
}
[numthreads(8,8,1)]
void RunoffFlux(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float4 previous=WaterFlux[p];
    precise float4 flux=float4(RunoffDirection(p,int2(1,0),previous.x),RunoffDirection(p,int2(0,1),previous.y),
        RunoffDirection(p,int2(-1,0),previous.z),RunoffDirection(p,int2(0,-1),previous.w));
    precise float total=dot(flux,1.0);
    if(total>0)flux*=min(1.0,WaterIn[p].r*_CellSize*_CellSize/(total*_DeltaTime));
    WaterFluxOut[p]=flux;
}
[numthreads(8,8,1)]
void RunoffWater(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float4 incoming=0;
    if(Inside(p+int2(1,0)))incoming.x=WaterFlux[p+int2(1,0)].z;
    if(Inside(p+int2(0,1)))incoming.y=WaterFlux[p+int2(0,1)].w;
    if(Inside(p+int2(-1,0)))incoming.z=WaterFlux[p+int2(-1,0)].x;
    if(Inside(p+int2(0,-1)))incoming.w=WaterFlux[p+int2(0,-1)].y;
    precise float4 outgoing=WaterFlux[p];
    precise float water=max(0,WaterIn[p].r+(dot(incoming,1.0)-dot(outgoing,1.0))*_DeltaTime/(_CellSize*_CellSize));
    precise float2 velocity=float2(outgoing.x-outgoing.z+incoming.z-incoming.x,
        outgoing.y-outgoing.w+incoming.w-incoming.y)/(2*max(water,0.00001)*_CellSize);
    precise float speed=abs(velocity.x)+abs(velocity.y);
    velocity*=min(1.0,0.4*_CellSize/(_DeltaTime*max(speed,0.00001)));
    WaterOut[p]=float4(water*(1-0.02*_DeltaTime),velocity,0);
}

precise float TerrainSlope(int2 p)
{
    int2 left=max(p-int2(1,0),0),right=min(p+int2(1,0),_Resolution-1);
    int2 south=max(p-int2(0,1),0),north=min(p+int2(0,1),_Resolution-1);
    return length(float2((Height(right)-Height(left))/((right.x-left.x)*_CellSize),
        (Height(north)-Height(south))/((north.y-south.y)*_CellSize)));
}

// Accelerated terrain-authoring runoff. Capacity follows water, speed and slope;
// available strata and bounded rock wear supply it. Every loss has a matching gain.
void RunoffExchange(int2 p,inout precise float3 beds[BED_LAYER_COUNT],inout precise float3 suspended,int top,precise float tau)
{
    precise float3 available=0;
    if(top>=0)available=beds[top];
    precise float3 mixture=available*SolidFraction+suspended;
    precise float3 fractions=_WeatheredRockFractions;
    if(Sum(mixture)>0)fractions=mixture/Sum(mixture);
    precise float slope=TerrainSlope(p);
    precise float capacity=WaterIn[p].r*min(0.14,0.55*length(Velocity(p))*slope);
    precise float response=1-exp(-4*_DeltaTime);
    [unroll] for(int material=0;material<3;material++)
    {
        precise float threshold=_MudErosionStress;
        if(material<2)threshold=1025.0*RelativeDensity*Gravity*_GrainSizes[material]*
            _CriticalShields[material]*(1+4*fractions.z);
        precise float mobility=saturate(tau/max(threshold,0.00001)-1);
        precise float exchange=(capacity*fractions[material]*mobility-suspended[material])*response;
        if(exchange>0)
        {
            exchange=min(exchange,available[material]*SolidFraction);
            if(top>=0)beds[top][material]-=exchange/SolidFraction;
        }
        else
        {
            exchange=max(exchange,-suspended[material]);
            beds[3][material]-=exchange/SolidFraction;
        }
        suspended[material]+=exchange;
    }
    precise float cover=0;
    for(int layer=0;layer<4;layer++)cover+=Sum(beds[layer]);
    precise float exposure=exp(-cover/_CoatingDepth-Sum(beds[4])/_MudCoatingDepth-Sum(beds[5])/_SandCoatingDepth);
    precise float spare=max(0,capacity-Sum(suspended));
    precise float hydraulicWear=spare*response*exposure*saturate((tau-2.2)/7.5);
    // Thermal/talus weathering on steep exposed cliff faces converts spalled rock into accounted talus sediment.
    precise float thermalWear=max(0,slope-0.72)*0.016*_DeltaTime*exposure;
    precise float wear=hydraulicWear+thermalWear;
    precise float rock=Bedrock[p];
    precise float nextRock=max(OriginalBedrock[p]-_MaximumRockErosion,rock-wear);
    // Use the actual representable precise float elevation loss, including on deep imported terrain.
    precise float loss=max(0,rock-nextRock);
    BedrockOut[p]=rock-loss;
    suspended+=loss*_WeatheredRockFractions;
}

[numthreads(8,8,1)]
void Exchange(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float3 beds[BED_LAYER_COUNT];
    for(int i=0;i<BED_LAYER_COUNT;i++)beds[i]=BedIn[int3(p,i)].gba;
    precise float3 suspended=SuspendedIn[p].gba;
    int top=Exposed(p);
    precise float3 available=SupplyAt(p);
    precise float3 fractions=SurfaceFractionsAt(p,available);
    precise float h=WetDepth(p),tau=Stress(p);
    bool wet=h>0.00001;
    if(_Runoff==0)wet=h>=0.05;
    if(_Runoff!=0)
        RunoffExchange(p,beds,suspended,top,tau);
    else if(wet && _DeltaTime>0)
    {
        [unroll] for(int material=0;material<3;material++)
        {
            precise float exchange=0;
            if(material==2)
            {
                // Declared cohesive-mud prior: excess-stress erosion and stress-limited settling.
                exchange=_MudErosionRate*max(0,tau/_MudErosionStress-1)*fractions.z*_DeltaTime;
                if(tau<_MudDepositionStress) exchange-=suspended.z*(1-exp(-_Settling.z*_DeltaTime/max(0.01,min(1.0,h))));
            }
            else
            {
                precise float theta=tau/(1025.0*RelativeDensity*Gravity*_GrainSizes[material]);
                precise float cohesiveResistance=1.0+4.0*fractions.z;
                precise float stage=max(0,theta/(_CriticalShields[material]*cohesiveResistance)-1);
                precise float dstar=_GrainSizes[material]*pow(RelativeDensity*Gravity/pow(1.05e-6,2),1.0/3.0);
                precise float referenceHeight=max(2*_GrainSizes[material],min(0.01*h,0.05));
                precise float concentration=min(0.05,0.015*_GrainSizes[material]/referenceHeight*pow(stage,1.5)/pow(abs(dstar),0.3));
                precise float mixingDepth=max(0.01,min(1.0,h));
                precise float target=concentration*mixingDepth*fractions[material];
                exchange=(target-suspended[material])*(1-exp(-_Settling[material]*_DeltaTime/mixingDepth));
            }
            if(exchange>0)
            {
                exchange=min(exchange,available[material]*SolidFraction);
                precise float3 removed=0;removed[material]=exchange/SolidFraction;
                RemoveSupply(beds,removed);
            }
            else
            {
                exchange=max(exchange,-suspended[material]);
                if(material==2)beds[4].z-=exchange/SolidFraction;
                else
                {
                    precise float2 deposited=0;
                    deposited[material]=-exchange/SolidFraction;
                    DepositGranular(beds,deposited);
                }
            }
            suspended[material]+=exchange;
        }
    }
    if(_Runoff==0)BalanceActiveLayer(beds);
    for(int layer=0;layer<BED_LAYER_COUNT;layer++) BedOut[int3(p,layer)]=float4(0,max(0,beds[layer]));
    SuspendedOut[p]=float4(0,max(0,suspended));
}

precise float2 TransferDirection(int2 p, int2 direction, precise float2 velocity, precise float2 currentDirection,
    precise float rate, precise float fraction, precise float suspended, int material)
{
    int2 neighbour=p+direction;
    bool wet=WetDepth(p)>0.00001;
    if(_Runoff==0)wet=WetDepth(p)>=0.05;
    if(!wet)return 0;
    if(!Inside(neighbour) && _Runoff==0)return 0;
    if(_Runoff==0 && WetDepth(neighbour)<0.05)return 0;
    precise float neighbourHeight;
    if(Inside(neighbour))neighbourHeight=Height(neighbour);
    else neighbourHeight=2*Height(p)-Height(p-direction);
    precise float slope=(Height(p)-neighbourHeight)/_CellSize;
    precise float along=max(0,dot(currentDirection,float2(direction)));
    precise float bed=rate*along*max(0,1+slope/0.6)*_DeltaTime/(_CellSize*SolidFraction);
    precise float repose=0.3;
    if(_Runoff==0)
    {
        repose=_MarineReposeSlopes[material];
    }
    precise float slump=max(0,slope-repose)*_CellSize*0.125*min(1.0,_DeltaTime)*fraction;
    if(_Runoff==0)slump*=Activity(p);
    if(material==2)slump*=0.2;
    bed+=slump;
    precise float suspension=suspended*max(0,dot(velocity,float2(direction)))*_DeltaTime/_CellSize;
    return float2(bed,suspension);
}

[numthreads(8,8,1)]
void Transfers(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float3 available=SupplyAt(p);
    precise float3 fractions=SurfaceFractionsAt(p,available);
    precise float3 suspended=SuspendedIn[p].gba;
    precise float2 velocity=Velocity(p);precise float speed=length(velocity),tau=Stress(p);
    precise float2 direction=0;if(speed>0)direction=velocity/speed;
    [unroll] for(int material=0;material<3;material++)
    {
        precise float rate=0;
        if(material<2)
        {
            precise float theta=tau/(1025.0*RelativeDensity*Gravity*_GrainSizes[material]);
            rate=8*sqrt(RelativeDensity*Gravity*pow(_GrainSizes[material],3))*
                pow(max(0,theta-_CriticalShields[material]*(1+4*fractions.z)),1.5)*fractions[material];
        }
        precise float2 east=TransferDirection(p,int2(1,0),velocity,direction,rate,fractions[material],suspended[material],material);
        precise float2 north=TransferDirection(p,int2(0,1),velocity,direction,rate,fractions[material],suspended[material],material);
        precise float2 west=TransferDirection(p,int2(-1,0),velocity,direction,rate,fractions[material],suspended[material],material);
        precise float2 south=TransferDirection(p,int2(0,-1),velocity,direction,rate,fractions[material],suspended[material],material);
        precise float4 bed=float4(east.x,north.x,west.x,south.x);
        precise float4 suspension=float4(east.y,north.y,west.y,south.y);
        precise float outgoing=dot(bed,1.0);
        if(outgoing>available[material] && outgoing>0){bed*=available[material]/outgoing;LimitCount[p]+=1;}
        precise float suspendedOut=dot(suspension,1.0);
        if(suspendedOut>suspended[material] && suspendedOut>0)suspension*=suspended[material]/suspendedOut;
        BedFluxOut[int3(p,material)]=bed;
        SuspensionFluxOut[int3(p,material)]=suspension;
    }
}

[numthreads(8,8,1)]
void ApplyTransfers(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float3 incoming=0,outgoing=0,suspended=SuspendedIn[p].gba,escaped=0;
    [unroll] for(int material=0;material<3;material++)
    {
        outgoing[material]=dot(BedFlux[int3(p,material)],1.0);
        precise float suspendedOut=dot(SuspensionFlux[int3(p,material)],1.0),suspendedIn=0;
        for(int d=0;d<4;d++)
        {
            int2 n=p+Directions[d];
            if(Inside(n))
            {
                incoming[material]+=BedFlux[int3(n,material)][(d+2)&3];
                suspendedIn+=SuspensionFlux[int3(n,material)][(d+2)&3];
            }
            else if(_Runoff!=0)
                escaped[material]+=BedFlux[int3(p,material)][d]*SolidFraction+SuspensionFlux[int3(p,material)][d];
        }
        suspended[material]=max(0,suspended[material]-suspendedOut)+suspendedIn;
    }
    precise float3 beds[BED_LAYER_COUNT];
    [unroll] for(int loadLayer=0;loadLayer<BED_LAYER_COUNT;loadLayer++)beds[loadLayer]=BedIn[int3(p,loadLayer)].gba;
    RemoveSupply(beds,outgoing);
    if(_Runoff==0)
    {
        DepositGranular(beds,incoming.xy);
        beds[4].z+=incoming.z;
    }
    else beds[3]+=incoming;
    if(_Runoff==0)BalanceActiveLayer(beds);
    [unroll] for(int writeLayer=0;writeLayer<BED_LAYER_COUNT;writeLayer++)BedOut[int3(p,writeLayer)]=float4(0,beds[writeLayer]);
    SuspendedOut[p]=float4(0,suspended);
    ExportedOut[p]=ExportedIn[p]+float4(0,escaped);
}

[numthreads(8,8,1)]
void Relax(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    int top=Exposed(p);
    precise float3 available=0;
    if(top>=0)available=BedIn[int3(p,top)].gba;
    precise float total=Sum(available);
    precise float3 fractions=available/max(total,0.0000001);
    // Dry loose deposits also slump. Rock never donates; mud raises the assumed repose slope.
    precise float repose=0.6+0.4*fractions.z;
    precise float4 flux=0;
    [unroll] for(int d=0;d<4;d++)
    {
        int2 neighbour=p+Directions[d];
        if(Inside(neighbour))flux[d]=0.125*max(0,Height(p)-Height(neighbour)-repose*_CellSize);
    }
    precise float outgoing=dot(flux,1.0);
    if(outgoing>total && outgoing>0)flux*=total/outgoing;
    for(int material=0;material<3;material++)
    {
        BedFluxOut[int3(p,material)]=flux*fractions[material];
        SuspensionFluxOut[int3(p,material)]=0;
    }
}

[numthreads(8,8,1)]
void Settle(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;if(!Inside(p))return;
    precise float3 beds[BED_LAYER_COUNT];
    [unroll] for(int load=0;load<BED_LAYER_COUNT;load++)beds[load]=BedIn[int3(p,load)].gba;
    precise float3 settling=SuspendedIn[p].gba/SolidFraction;
    if(_Runoff==0)
    {
        DepositGranular(beds,settling.xy);
        beds[4].z+=settling.z;
    }
    else beds[3]+=settling;
    for(int layer=0;layer<BED_LAYER_COUNT;layer++)
        BedOut[int3(p,layer)]=float4(0,beds[layer]);
    SuspendedOut[p]=0;
}
